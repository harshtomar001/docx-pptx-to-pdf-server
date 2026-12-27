using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PdfStudioApi.Configuration;
using PdfStudioApi.ConversionService;
using Xunit;

namespace PdfStudioApi.Tests;

[Collection("Controller tests")]
public sealed class RequestDeadlineIntegrationTests : IDisposable
{
    private readonly string _rootDirectory = Path.Combine(
        Path.GetTempPath(),
        $"RequestDeadlineTests_{Guid.NewGuid():N}");

    public RequestDeadlineIntegrationTests()
    {
        Directory.CreateDirectory(_rootDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplicationDeadlineExpiresDuringConversion_Returns504WithTraceIdAndCleansFiles()
    {
        var slowService = new ControllableConversionService();
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");

        using var factory = CreateFactory(
            deadlineSeconds: 0.25,
            permitLimit: 1,
            queueLimit: 2,
            uploadDirectory: uploadDirectory,
            conversionService: slowService);

        using var client = factory.CreateClient();
        using var request = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal(1, slowService.CallCount);
        Assert.True(slowService.LastCancellationObserved);

        string body = await response.Content.ReadAsStringAsync();
        using JsonDocument json = JsonDocument.Parse(body);
        JsonElement root = json.RootElement;

        Assert.Equal(504, root.GetProperty("status").GetInt32());
        Assert.True(
            root.TryGetProperty("traceId", out JsonElement traceIdElement) &&
            !string.IsNullOrWhiteSpace(traceIdElement.GetString()),
            "504 ProblemDetails response must include a non-empty traceId.");
        Assert.DoesNotContain("OperationCanceledException", body, StringComparison.OrdinalIgnoreCase);

        var storagePaths = factory.Services.GetRequiredService<StoragePaths>();
        Assert.NotNull(slowService.LastInputPath);
        Assert.False(File.Exists(slowService.LastInputPath));
        Assert.False(File.Exists(Path.Combine(
            storagePaths.ConvertedDirectory,
            Path.GetFileNameWithoutExtension(slowService.LastInputPath) + ".pdf")));
    }

    [Fact]
    public async Task ApplicationDeadlineExpiresWhileQueued_Returns504AndDoesNotBlockSubsequentRequests()
    {
        var service = new ControllableConversionService
        {
            HoldFirstCallUntilReleased = true
        };
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");

        using var factory = CreateFactory(
            deadlineSeconds: 0.3,
            permitLimit: 1,
            queueLimit: 2,
            uploadDirectory: uploadDirectory,
            conversionService: service);

        using var client = factory.CreateClient();

        // Request A holds the single concurrency permit until explicitly released.
        using var requestA = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));
        Task<HttpResponseMessage> taskA = client.SendAsync(requestA);
        await service.WaitForStartAsync();

        // Request B enters the queue and times out at 0.3s while A is still holding the permit.
        using var requestB = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage responseB = await client.SendAsync(requestB);

        Assert.Equal(HttpStatusCode.GatewayTimeout, responseB.StatusCode);
        Assert.Equal(1, service.CallCount);

        // Release A so the concurrency permit becomes available again.
        service.ReleaseNext();
        using HttpResponseMessage responseA = await taskA;
        Assert.True(
            responseA.StatusCode == HttpStatusCode.OK ||
            responseA.StatusCode == HttpStatusCode.GatewayTimeout);

        // Verify a subsequent request C is not blocked and succeeds.
        service.AutoComplete = true;
        using var requestC = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage responseC = await client.SendAsync(requestC);

        Assert.Equal(HttpStatusCode.OK, responseC.StatusCode);
        Assert.NotNull(service.LastInputPath);
        Assert.False(File.Exists(service.LastInputPath));
    }

    [Fact]
    public async Task ClientDisconnectDuringConversion_CancelsConversionAndCleansFiles()
    {
        var service = new ControllableConversionService();
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");

        using var factory = CreateFactory(
            deadlineSeconds: 30.0,
            permitLimit: 1,
            queueLimit: 2,
            uploadDirectory: uploadDirectory,
            conversionService: service);

        using var client = factory.CreateClient();
        using var clientCts = new CancellationTokenSource();
        using var request = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));

        Task<HttpResponseMessage> responseTask = client.SendAsync(request, clientCts.Token);

        await service.WaitForStartAsync();
        clientCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await responseTask);

        // Allow server-side catch/cleanup to finish.
        await service.WaitForCleanupAsync();

        Assert.True(service.LastCancellationObserved);
        var storagePaths = factory.Services.GetRequiredService<StoragePaths>();
        Assert.NotNull(service.LastInputPath);
        Assert.False(File.Exists(service.LastInputPath));
        Assert.False(File.Exists(Path.Combine(
            storagePaths.ConvertedDirectory,
            Path.GetFileNameWithoutExtension(service.LastInputPath) + ".pdf")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ConversionTimeoutOptions_InvalidDeadline_ThrowsInvalidOperationException(
        double deadlineSeconds)
    {
        var options = new ConversionTimeoutOptions
        {
            RequestDeadlineSeconds = deadlineSeconds
        };

        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    private WebApplicationFactory<Program> CreateFactory(
        double deadlineSeconds,
        int permitLimit,
        int queueLimit,
        string uploadDirectory,
        IConversionService conversionService)
    {
        string convertedDirectory = Path.Combine(_rootDirectory, $"converted_{Guid.NewGuid():N}");
        string documentDirectory = Path.Combine(_rootDirectory, $"documents_{Guid.NewGuid():N}");

        return new WebApplicationFactory<Program>()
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
                        ["Concurrency:PermitLimit"] = permitLimit.ToString(),
                        ["Concurrency:QueueLimit"] = queueLimit.ToString(),
                        ["ConversionTimeout:RequestDeadlineSeconds"] =
                            deadlineSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    };

                    configuration.AddInMemoryCollection(settings);
                });

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConversionService>();
                    services.AddSingleton(conversionService);
                });
            });
    }

    private static HttpRequestMessage CreateMultipartPptxRequest(string deviceId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/PDFStudio/pptx-to-pdf");
        request.Headers.Add("X-Device-ID", deviceId);

        var multipart = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(CreateValidPptxBytes());
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(
            "application/vnd.openxmlformats-officedocument.presentationml.presentation");
        multipart.Add(fileContent, "file", "deadline-test.pptx");

        request.Content = multipart;
        return request;
    }

    private static byte[] CreateValidPptxBytes()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                    <Default Extension="xml" ContentType="application/xml"/>
                </Types>
                """);

            AddEntry(archive, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                    <Relationship Id="rId1"
                        Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"
                        Target="ppt/presentation.xml"/>
                </Relationships>
                """);

            AddEntry(archive, "ppt/presentation.xml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <presentation xmlns="http://schemas.openxmlformats.org/presentationml/2006/main"
                    xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                </presentation>
                """);

            AddEntry(archive, "ppt/_rels/presentation.xml.rels", """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                </Relationships>
                """);
        }

        return stream.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var entryStream = entry.Open();
        using var writer = new StreamWriter(entryStream);
        writer.Write(content);
    }

    private sealed class ControllableConversionService : IConversionService
    {
        private readonly Channel<bool> _started = Channel.CreateUnbounded<bool>();
        private readonly Channel<bool> _release = Channel.CreateUnbounded<bool>();
        private readonly TaskCompletionSource<bool> _cancelledOrFinished =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public bool LastCancellationObserved { get; private set; }
        public string? LastInputPath { get; private set; }
        public bool AutoComplete { get; set; }
        public bool HoldFirstCallUntilReleased { get; set; }

        public async Task<string> ConvertPptxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            int callNumber = Interlocked.Increment(ref _callCount);
            LastInputPath = inputPath;
            await _started.Writer.WriteAsync(true, CancellationToken.None);

            try
            {
                if (!AutoComplete)
                {
                    if (HoldFirstCallUntilReleased && callNumber == 1)
                    {
                        await _release.Reader.ReadAsync(CancellationToken.None);
                    }
                    else
                    {
                        await _release.Reader.ReadAsync(cancellationToken);
                    }
                }

                string outputPath = Path.ChangeExtension(inputPath, ".pdf");
                await File.WriteAllBytesAsync(
                    outputPath,
                    Encoding.UTF8.GetBytes("%PDF-1.7\nDeadline test PDF"),
                    cancellationToken);

                return outputPath;
            }
            catch (OperationCanceledException)
            {
                LastCancellationObserved = true;
                throw;
            }
            finally
            {
                _cancelledOrFinished.TrySetResult(true);
            }
        }

        public Task<string> ConvertDocxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            return ConvertPptxToPdfAsync(inputPath, cancellationToken);
        }

        public async Task WaitForStartAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _started.Reader.ReadAsync(timeout.Token);
        }

        public void ReleaseNext()
        {
            _release.Writer.TryWrite(true);
        }

        public async Task WaitForCleanupAsync()
        {
            await _cancelledOrFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
        }
    }
}
