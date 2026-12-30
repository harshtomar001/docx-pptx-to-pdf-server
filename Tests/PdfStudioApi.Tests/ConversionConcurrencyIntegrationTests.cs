using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PdfStudioApi.ConversionService;
using Xunit;

namespace PdfStudioApi.Tests;

[Collection("Controller tests")]
public sealed class ConversionConcurrencyIntegrationTests : IDisposable
{
    private readonly string _rootDirectory = Path.Combine(
        Path.GetTempPath(),
        $"ConversionConcurrencyTests_{Guid.NewGuid():N}");

    private readonly BlockingConversionService _fakeService = new();

    private readonly WebApplicationFactory<Program> _factory;

    private readonly HttpClient _client;

    public ConversionConcurrencyIntegrationTests()
    {
        Directory.CreateDirectory(_rootDirectory);

        string uploadDirectory = Path.Combine(_rootDirectory, "uploads");
        string convertedDirectory = Path.Combine(_rootDirectory, "converted");
        string documentDirectory = Path.Combine(_rootDirectory, "documents");

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, configuration) =>
                {
                    var settings = new Dictionary<string, string?>
                    {
                        ["Gotenberg:BaseUrl"] = "http://localhost:3000",

                        ["Storage:UploadDirectory"] = uploadDirectory,
                        ["Storage:ConvertedDirectory"] = convertedDirectory,
                        ["Storage:DocumentUploadDirectory"] = documentDirectory,

                        ["Storage:CleanupEnabled"] = "false",

                        ["Auth:AllowLegacyDeviceIdFallback"] = "true",
                        ["Auth:LegacyFallbackStartedAtUtc"] = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        ["Auth:LegacyFallbackCutoffUtc"] = DateTimeOffset.UtcNow.AddDays(14).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        ["Auth:LegacyDevicePermitLimitPerMinute"] = "10",
                        ["Auth:LegacyGlobalPermitLimitPerMinute"] = "20",

                        ["Concurrency:PermitLimit"] = "1",
                        ["Concurrency:QueueLimit"] = "2"
                    };

                    configuration.AddInMemoryCollection(settings);
                });

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConversionService>();

                    services.AddSingleton<IConversionService>(_fakeService);
                });
            });

        _client = _factory.CreateClient(
            new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false
            });
    }

    // ---------------------------------------------------------
    // TEST 1:
    // One active request, two queued requests, fourth rejected.
    // Also verifies FIFO processing and permit recovery.
    // ---------------------------------------------------------

    [Fact]
    public async Task ConversionConcurrency_EnforcesPermitQueueAndFifoOrder()
    {
        string deviceId = Guid.NewGuid().ToString("D");
        using var requestA = CreateConversionRequest( deviceId);
        using var requestB = CreateConversionRequest( deviceId);
        using var requestC = CreateConversionRequest( deviceId);
        using var requestD = CreateConversionRequest( deviceId);

        Task<HttpResponseMessage> taskA =
            _client.SendAsync(requestA);

        int firstStarted = await _fakeService.WaitForNextConversionAsync();

        Assert.Equal(1, firstStarted);

        Task<HttpResponseMessage> taskB =
            _client.SendAsync(requestB);

        await Task.Delay(150);

        Assert.False(taskB.IsCompleted);

        Task<HttpResponseMessage> taskC =
            _client.SendAsync(requestC);

        await Task.Delay(150);

        Assert.False(taskC.IsCompleted);

        // The permit and both queue slots are occupied.
        using HttpResponseMessage responseD =
            await _client.SendAsync(requestD);

        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            responseD.StatusCode);

        Assert.Equal(1, _fakeService.CallCount);

        // Release A. B must be the next conversion.
        _fakeService.ReleaseNextConversion();

        using HttpResponseMessage responseA = await taskA;

        Assert.Equal(HttpStatusCode.OK, responseA.StatusCode);

        int secondStarted =
            await _fakeService.WaitForNextConversionAsync();

        Assert.Equal(2, secondStarted);

        // Release B. C must be next.
        _fakeService.ReleaseNextConversion();

        using HttpResponseMessage responseB = await taskB;

        Assert.Equal(HttpStatusCode.OK, responseB.StatusCode);

        int thirdStarted =
            await _fakeService.WaitForNextConversionAsync();

        Assert.Equal(3, thirdStarted);

        _fakeService.ReleaseNextConversion();

        using HttpResponseMessage responseC = await taskC;

        Assert.Equal(HttpStatusCode.OK, responseC.StatusCode);

        Assert.Equal(3, _fakeService.CallCount);
    }

    // ---------------------------------------------------------
    // TEST 2:
    // Cancelling a queued request must not permanently consume
    // a queue slot or prevent subsequent requests from running.
    // ---------------------------------------------------------

    [Fact]
    public async Task QueuedRequestCancellation_DoesNotBlockNextRequest()
    {
        string deviceId = Guid.NewGuid().ToString("D");
        using var requestA = CreateConversionRequest( deviceId);
        using var requestB = CreateConversionRequest( deviceId);
        using var requestC = CreateConversionRequest(deviceId);

        using var cancellationSource = new CancellationTokenSource();

        Task<HttpResponseMessage> taskA =
            _client.SendAsync(requestA);

        int firstStarted =
            await _fakeService.WaitForNextConversionAsync();

        Assert.Equal(1, firstStarted);

        Task<HttpResponseMessage> taskB =
            _client.SendAsync(
                requestB,
                cancellationSource.Token);

        await Task.Delay(150);

        Assert.False(taskB.IsCompleted);

        // Cancel B while it is waiting in the limiter queue.
        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await taskB);

        // C should now be able to enter the queue.
        Task<HttpResponseMessage> taskC =
            _client.SendAsync(requestC);

        await Task.Delay(150);

        Assert.False(taskC.IsCompleted);

        Assert.Equal(1, _fakeService.CallCount);

        // Release A. C should now start.
        _fakeService.ReleaseNextConversion();

        using HttpResponseMessage responseA = await taskA;

        Assert.Equal(HttpStatusCode.OK, responseA.StatusCode);

        int secondStarted =
            await _fakeService.WaitForNextConversionAsync();

        Assert.Equal(2, secondStarted);

        _fakeService.ReleaseNextConversion();

        using HttpResponseMessage responseC = await taskC;

        Assert.Equal(HttpStatusCode.OK, responseC.StatusCode);

        Assert.Equal(2, _fakeService.CallCount);
    }

    // ---------------------------------------------------------
    // TEST HELPERS
    // ---------------------------------------------------------

    private static HttpRequestMessage CreateConversionRequest(string deviceId)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/PDFStudio/pptx-to-pdf");

        request.Headers.Add("X-Device-ID", deviceId);

        var multipart = new MultipartFormDataContent();

        var fileContent = new ByteArrayContent(CreateValidPptx());

        fileContent.Headers.ContentType =
            new MediaTypeHeaderValue(
                "application/vnd.openxmlformats-officedocument.presentationml.presentation");

        multipart.Add(fileContent, "file", "test.pptx");

        request.Content = multipart;

        return request;
    }

    private static byte[] CreateValidPptx()
    {
        using var stream = new MemoryStream();

        using (var archive = new ZipArchive(
            stream,
            ZipArchiveMode.Create,
            true))
        {
            AddEntry(
                archive,
                "[Content_Types].xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                    <Default Extension="xml" ContentType="application/xml"/>
                </Types>
                """);

            AddEntry(
                archive,
                "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                    <Relationship Id="rId1"
                        Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"
                        Target="ppt/presentation.xml"/>
                </Relationships>
                """);

            AddEntry(
                archive,
                "ppt/presentation.xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <presentation xmlns="http://schemas.openxmlformats.org/presentationml/2006/main"
                    xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                </presentation>
                """);

            AddEntry(
                archive,
                "ppt/_rels/presentation.xml.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                </Relationships>
                """);
        }

        return stream.ToArray();
    }

    private static void AddEntry(
        ZipArchive archive,
        string name,
        string content)
    {
        var entry = archive.CreateEntry(name);

        using var entryStream = entry.Open();
        using var writer = new StreamWriter(entryStream);

        writer.Write(content);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();

        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    // ---------------------------------------------------------
    // BLOCKING FAKE CONVERSION SERVICE
    // ---------------------------------------------------------

    private sealed class BlockingConversionService : IConversionService
    {
        private readonly Channel<int> _started =
            Channel.CreateUnbounded<int>();

        private readonly Channel<bool> _release =
            Channel.CreateUnbounded<bool>();

        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public async Task<string> ConvertPptxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            int requestNumber = Interlocked.Increment(ref _callCount);

            await _started.Writer.WriteAsync(
                requestNumber,
                cancellationToken);

            // Keep conversion active until the test releases it.
            await _release.Reader.ReadAsync(cancellationToken);

            string outputPath = Path.ChangeExtension(inputPath, ".pdf");

            await File.WriteAllBytesAsync(
                outputPath,
                Encoding.UTF8.GetBytes("%PDF-1.7\nIntegration test PDF"),
                cancellationToken);

            return outputPath;
        }

        public Task<string> ConvertDocxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            return ConvertPptxToPdfAsync(
                inputPath,
                cancellationToken);
        }

        public async Task<int> WaitForNextConversionAsync()
        {
            using var timeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(10));

            return await _started.Reader.ReadAsync(timeout.Token);
        }

        public void ReleaseNextConversion()
        {
            _release.Writer.TryWrite(true);
        }
    }
}
