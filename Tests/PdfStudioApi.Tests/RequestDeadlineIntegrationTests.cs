using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
        int jsonStart = body.IndexOf('{');
        int jsonEnd = body.LastIndexOf('}');
        Assert.True(jsonStart >= 0 && jsonEnd > jsonStart, $"Expected JSON body, got: {body}");
        string jsonPayload = body[jsonStart..(jsonEnd + 1)];
        using JsonDocument json = JsonDocument.Parse(jsonPayload);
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
        await Task.Delay(100);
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

        factory.UseKestrel(0);
        factory.StartServer();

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

    [Fact]
    public async Task SlowMultipartUploadCompletingBeforeDeadline_Succeeds()
    {
        var service = new ControllableConversionService { AutoComplete = true };
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");

        using var factory = CreateFactory(
            deadlineSeconds: 2.0,
            permitLimit: 1,
            queueLimit: 2,
            uploadDirectory: uploadDirectory,
            conversionService: service);

        using var client = factory.CreateClient();
        using var request = CreateSlowMultipartPptxRequest(
            Guid.NewGuid().ToString("D"),
            CreateValidPptxBytes(),
            stallMidUpload: false,
            preDelayMs: 150);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, service.CallCount);
    }

    [Fact]
    public async Task ApplicationDeadlineExpiresDuringMultipartParsing_Returns504AndUnblocksNextRequest()
    {
        var service = new ControllableConversionService { AutoComplete = true };
        var trackedTasks = new ConcurrentBag<Task>();
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");

        using var factory = CreateFactory(
            deadlineSeconds: 0.25,
            permitLimit: 1,
            queueLimit: 2,
            uploadDirectory: uploadDirectory,
            conversionService: service,
            readTaskTracker: task => trackedTasks.Add(task));

        factory.UseKestrel(0);
        factory.StartServer();

        Uri baseAddress = factory.ClientOptions.BaseAddress;
        // > 64 KiB partial payload forces FormFeature to spill to ASPNETCORE_*.tmp on disk.
        byte[] partialPayload = new byte[128 * 1024];
        Array.Fill(partialPayload, (byte)'S');
        string boundary = $"----SlowTest{Guid.NewGuid():N}";
        byte[] header = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"file\"; filename=\"slow.pptx\"\r\n" +
            "Content-Type: application/octet-stream\r\n\r\n");
        byte[] footer = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
        long totalLen = header.Length + partialPayload.Length + 4096 + footer.Length;

        string rawHeaders =
            $"POST /PDFStudio/pptx-to-pdf HTTP/1.1\r\n" +
            $"Host: {baseAddress.Authority}\r\n" +
            $"Content-Type: multipart/form-data; boundary={boundary}\r\n" +
            $"Content-Length: {totalLen}\r\n" +
            $"X-Device-ID: {Guid.NewGuid():D}\r\n\r\n";

        string rawResponse;
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(baseAddress.Host, baseAddress.Port);
            using NetworkStream netStream = tcp.GetStream();
            await netStream.WriteAsync(Encoding.ASCII.GetBytes(rawHeaders));
            await netStream.WriteAsync(header);
            await netStream.WriteAsync(partialPayload);
            await netStream.FlushAsync();

            var responseBuffer = new MemoryStream();
            byte[] readBuf = new byte[4096];
            while (true)
            {
                try
                {
                    int n = await netStream.ReadAsync(readBuf, 0, readBuf.Length).WaitAsync(TimeSpan.FromSeconds(5));
                    if (n == 0)
                    {
                        break;
                    }

                    responseBuffer.Write(readBuf, 0, n);
                    string current = Encoding.UTF8.GetString(responseBuffer.ToArray());
                    if (current.Contains("\"traceId\"", StringComparison.Ordinal) && current.Contains('}', StringComparison.Ordinal))
                    {
                        break;
                    }
                }
                catch (IOException) when (responseBuffer.Length > 0)
                {
                    break;
                }
            }

            rawResponse = Encoding.UTF8.GetString(responseBuffer.ToArray());

            // Verify while socket is still open that the original ReadFormAsync task has already terminated.
            Task trackedTask = Assert.Single(trackedTasks);
            await trackedTask.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(trackedTask.IsCompleted);
            Assert.True(trackedTask.IsCanceled || trackedTask.IsFaulted);

            // Attempt to trickle more bytes after 504; server must not accept/buffer them.
            try
            {
                await netStream.WriteAsync(new byte[1024]);
                await netStream.FlushAsync();
            }
            catch (IOException)
            {
                // Expected when Kestrel closes the connection after 504.
            }
        }

        Assert.StartsWith("HTTP/1.1 504", rawResponse, StringComparison.Ordinal);
        Assert.Equal(0, service.CallCount);
        string[] leakedTempFiles = Directory.GetFiles(Path.GetTempPath(), "ASPNETCORE_*.tmp")
            .Where(p =>
            {
                try
                {
                    return File.GetCreationTimeUtc(p) > DateTime.UtcNow.AddSeconds(-5) &&
                           new FileInfo(p).Length >= 100 * 1024;
                }
                catch (FileNotFoundException)
                {
                    return false;
                }
            })
            .ToArray();
        Assert.True(leakedTempFiles.Length == 0, $"Leaked ASPNETCORE temp files: {string.Join(", ", leakedTempFiles)}");

        int bodyStart = rawResponse.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(bodyStart > 0);
        string body = rawResponse[(bodyStart + 4)..];
        int jsonStart = body.IndexOf('{');
        int jsonEnd = body.LastIndexOf('}');
        Assert.True(jsonStart >= 0 && jsonEnd > jsonStart, $"Expected JSON body, got: {body}");
        string jsonPayload = body[jsonStart..(jsonEnd + 1)];
        using JsonDocument json = JsonDocument.Parse(jsonPayload);
        JsonElement root = json.RootElement;
        Assert.Equal(504, root.GetProperty("status").GetInt32());
        Assert.True(
            root.TryGetProperty("traceId", out JsonElement traceIdElement) &&
            !string.IsNullOrWhiteSpace(traceIdElement.GetString()),
            "504 ProblemDetails response must include a non-empty traceId.");

        // Subsequent valid conversion must succeed (permits released).
        using var client = factory.CreateClient();
        using var followup = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage followupResponse = await client.SendAsync(followup);
        Assert.Equal(HttpStatusCode.OK, followupResponse.StatusCode);
        Assert.Equal(1, service.CallCount);
    }

    [Fact]
    public async Task ResponseWriteFailureDuring504_StillCancelsAndObservesMultipartReadAndUnblocksNextRequest()
    {
        var service = new ControllableConversionService { AutoComplete = true };
        var trackedTasks = new ConcurrentBag<Task>();
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");

        using var factory = CreateFactory(
            deadlineSeconds: 0.25,
            permitLimit: 1,
            queueLimit: 2,
            uploadDirectory: uploadDirectory,
            conversionService: service,
            readTaskTracker: task => trackedTasks.Add(task),
            configureExtraServices: services =>
                services.AddSingleton<IStartupFilter, ThrowOn504WriteStartupFilter>());

        factory.UseKestrel(0);
        factory.StartServer();

        Uri baseAddress = factory.ClientOptions.BaseAddress;
        byte[] partialPayload = new byte[128 * 1024];
        Array.Fill(partialPayload, (byte)'W');
        string boundary = $"----WriteFailTest{Guid.NewGuid():N}";
        byte[] header = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"file\"; filename=\"write-fail.pptx\"\r\n" +
            "Content-Type: application/octet-stream\r\n\r\n");
        byte[] footer = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
        long totalLen = header.Length + partialPayload.Length + 4096 + footer.Length;

        string rawHeaders =
            $"POST /PDFStudio/pptx-to-pdf HTTP/1.1\r\n" +
            $"Host: {baseAddress.Authority}\r\n" +
            $"Content-Type: multipart/form-data; boundary={boundary}\r\n" +
            $"Content-Length: {totalLen}\r\n" +
            $"X-Device-ID: {Guid.NewGuid():D}\r\n\r\n";

        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(baseAddress.Host, baseAddress.Port);
            using NetworkStream netStream = tcp.GetStream();
            await netStream.WriteAsync(Encoding.ASCII.GetBytes(rawHeaders));
            await netStream.WriteAsync(header);
            await netStream.WriteAsync(partialPayload);
            await netStream.FlushAsync();

            // Wait for the deadline to expire, 504 write to fail, and readTask to be cancelled & observed.
            DateTime waitUntil = DateTime.UtcNow.AddSeconds(5);
            while (trackedTasks.IsEmpty && DateTime.UtcNow < waitUntil)
            {
                await Task.Delay(25);
            }

            Task trackedTask = Assert.Single(trackedTasks);
            await trackedTask.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(trackedTask.IsCompleted);
            Assert.True(trackedTask.IsCanceled || trackedTask.IsFaulted);
        }

        Assert.Equal(0, service.CallCount);
        string[] leakedTempFiles = Directory.GetFiles(Path.GetTempPath(), "ASPNETCORE_*.tmp")
            .Where(p =>
            {
                try
                {
                    return File.GetCreationTimeUtc(p) > DateTime.UtcNow.AddSeconds(-5) &&
                           new FileInfo(p).Length >= 100 * 1024;
                }
                catch (FileNotFoundException)
                {
                    return false;
                }
            })
            .ToArray();
        Assert.True(leakedTempFiles.Length == 0, $"Leaked ASPNETCORE temp files: {string.Join(", ", leakedTempFiles)}");

        // Subsequent valid conversion must succeed (permits released and middleware did not crash).
        using var client = factory.CreateClient();
        using var followup = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage followupResponse = await client.SendAsync(followup);
        Assert.Equal(HttpStatusCode.OK, followupResponse.StatusCode);
        Assert.Equal(1, service.CallCount);
    }

    [Fact]
    public async Task ClientDisconnectDuringMultipartParsing_DoesNotInvokeControllerAndUnblocksNextRequest()
    {
        var service = new ControllableConversionService { AutoComplete = true };
        var trackedTasks = new ConcurrentBag<Task>();
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");

        using var factory = CreateFactory(
            deadlineSeconds: 30.0,
            permitLimit: 1,
            queueLimit: 2,
            uploadDirectory: uploadDirectory,
            conversionService: service,
            readTaskTracker: task => trackedTasks.Add(task));

        factory.UseKestrel(0);
        factory.StartServer();

        Uri baseAddress = factory.ClientOptions.BaseAddress;
        byte[] payload = CreateValidPptxBytes();
        string boundary = $"----SlowTest{Guid.NewGuid():N}";
        byte[] header = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"file\"; filename=\"slow.pptx\"\r\n" +
            "Content-Type: application/octet-stream\r\n\r\n");
        byte[] footer = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
        long totalLen = header.Length + payload.Length + footer.Length;

        string rawHeaders =
            $"POST /PDFStudio/pptx-to-pdf HTTP/1.1\r\n" +
            $"Host: {baseAddress.Authority}\r\n" +
            $"Content-Type: multipart/form-data; boundary={boundary}\r\n" +
            $"Content-Length: {totalLen}\r\n" +
            $"X-Device-ID: {Guid.NewGuid():D}\r\n" +
            $"Connection: close\r\n\r\n";

        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(baseAddress.Host, baseAddress.Port);
            using NetworkStream netStream = tcp.GetStream();
            await netStream.WriteAsync(Encoding.ASCII.GetBytes(rawHeaders));
            await netStream.WriteAsync(header);
            await netStream.WriteAsync(payload.AsMemory(0, payload.Length / 2));
            await netStream.FlushAsync();
            await Task.Delay(150);
        }

        await Task.Delay(150);
        Assert.Equal(0, service.CallCount);
        Task trackedTask = Assert.Single(trackedTasks);
        await trackedTask.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(trackedTask.IsCompleted);
        Assert.True(trackedTask.IsCanceled || trackedTask.IsFaulted);

        // Subsequent valid conversion must succeed.
        using var client = factory.CreateClient();
        using var followup = CreateMultipartPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage followupResponse = await client.SendAsync(followup);
        Assert.Equal(HttpStatusCode.OK, followupResponse.StatusCode);
        Assert.Equal(1, service.CallCount);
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
        IConversionService conversionService,
        Action<Task>? readTaskTracker = null,
        Action<IServiceCollection>? configureExtraServices = null)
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
                        ["Auth:AllowLegacyDeviceIdFallback"] = "true",
                        ["Auth:LegacyFallbackStartedAtUtc"] = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        ["Auth:LegacyFallbackCutoffUtc"] = DateTimeOffset.UtcNow.AddDays(14).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        ["Auth:LegacyDevicePermitLimitPerMinute"] = "20",
                        ["Auth:LegacyGlobalPermitLimitPerMinute"] = "50",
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
                    if (readTaskTracker is not null)
                    {
                        services.AddSingleton(readTaskTracker);
                    }
                    configureExtraServices?.Invoke(services);
                });
            });
    }

    private static HttpRequestMessage CreateSlowMultipartPptxRequest(
        string deviceId,
        byte[] payload,
        bool stallMidUpload,
        int preDelayMs = 0)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/PDFStudio/pptx-to-pdf");
        request.Headers.Add("X-Device-ID", deviceId);
        request.Content = new SlowMultipartContent(payload, stallMidUpload, preDelayMs);
        return request;
    }

    private sealed class SlowMultipartContent : HttpContent
    {
        private readonly byte[] _header;
        private readonly byte[] _payload;
        private readonly byte[] _footer;
        private readonly bool _stallMidUpload;
        private readonly int _preDelayMs;

        public SlowMultipartContent(byte[] payload, bool stallMidUpload, int preDelayMs)
        {
            string boundary = $"----SlowTest{Guid.NewGuid():N}";
            _header = Encoding.UTF8.GetBytes(
                $"--{boundary}\r\n" +
                "Content-Disposition: form-data; name=\"file\"; filename=\"slow.pptx\"\r\n" +
                "Content-Type: application/octet-stream\r\n\r\n");
            _payload = payload;
            _footer = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
            _stallMidUpload = stallMidUpload;
            _preDelayMs = preDelayMs;
            Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        }

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            await stream.WriteAsync(_header, cancellationToken);
            int half = Math.Max(1, _payload.Length / 2);
            await stream.WriteAsync(_payload.AsMemory(0, half), cancellationToken);
            await stream.FlushAsync(cancellationToken);

            if (_preDelayMs > 0)
            {
                await Task.Delay(_preDelayMs, cancellationToken);
            }

            if (_stallMidUpload)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }

            await stream.WriteAsync(_payload.AsMemory(half), cancellationToken);
            await stream.WriteAsync(_footer, cancellationToken);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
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

    private sealed class ThrowOn504WriteStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(async (context, middlewareNext) =>
                {
                    Stream originalBody = context.Response.Body;
                    context.Response.Body = new ThrowOn504WriteStream(
                        originalBody,
                        () => context.Response.StatusCode == StatusCodes.Status504GatewayTimeout);
                    try
                    {
                        await middlewareNext(context);
                    }
                    finally
                    {
                        context.Response.Body = originalBody;
                    }
                });

                next(app);
            };
        }
    }

    private sealed class ThrowOn504WriteStream(Stream inner, Func<bool> shouldThrow) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (shouldThrow())
            {
                throw new IOException("Simulated write failure during 504 response.");
            }

            inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (shouldThrow())
            {
                return Task.FromException(new IOException("Simulated write failure during 504 response."));
            }

            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (shouldThrow())
            {
                return ValueTask.FromException(new IOException("Simulated write failure during 504 response."));
            }

            return inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
