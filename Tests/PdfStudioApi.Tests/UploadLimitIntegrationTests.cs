using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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

public sealed class UploadLimitIntegrationTests : IDisposable
{
    private readonly string _rootDirectory = Path.Combine(
        Path.GetTempPath(),
        $"UploadLimitIntegrationTests_{Guid.NewGuid():N}");

    public UploadLimitIntegrationTests()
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
    public async Task RequestWithinConfiguredLimit_ReachesNormalEndpointProcessing()
    {
        var fakeService = new StubConversionService();

        using var factory = CreateFactory(
            maxFileSizeBytes: 64 * 1024,
            maxRequestBodySizeBytes: 128 * 1024,
            conversionService: fakeService);

        using var client = factory.CreateClient();
        using var request = CreateMultipartPptxRequest(
            CreateValidPptxBytes(),
            Guid.NewGuid().ToString("D"));

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, fakeService.CallCount);
    }

    [Fact]
    public async Task MultipartUploadExceedingMultipartLimit_Returns413WithProblemDetailsAndTraceId()
    {
        var fakeService = new StubConversionService();

        // Small limits so we do not allocate hundreds of megabytes.
        using var factory = CreateFactory(
            maxFileSizeBytes: 512,
            maxRequestBodySizeBytes: 1024,
            conversionService: fakeService);

        using var client = factory.CreateClient();
        byte[] oversizedPayload = new byte[4096];
        Array.Fill(oversizedPayload, (byte)'A');

        using var request = CreateMultipartPptxRequest(
            oversizedPayload,
            Guid.NewGuid().ToString("D"));

        using HttpResponseMessage response = await client.SendAsync(request);

        string body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.RequestEntityTooLarge,
            $"Expected 413 but got {(int)response.StatusCode} ({response.StatusCode}). Body: {body}");
        Assert.Equal(0, fakeService.CallCount);
        using JsonDocument json = JsonDocument.Parse(body);
        JsonElement root = json.RootElement;

        Assert.Equal(413, root.GetProperty("status").GetInt32());
        Assert.True(
            root.TryGetProperty("traceId", out JsonElement traceIdElement) &&
            !string.IsNullOrWhiteSpace(traceIdElement.GetString()),
            "ProblemDetails response must include a non-empty traceId.");
        Assert.DoesNotContain("InvalidDataException", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MalformedMultipartRequest_IsNotMisclassifiedAs413()
    {
        var fakeService = new StubConversionService();

        using var factory = CreateFactory(
            maxFileSizeBytes: 64 * 1024,
            maxRequestBodySizeBytes: 128 * 1024,
            conversionService: fakeService);

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/PDFStudio/pptx-to-pdf");
        request.Headers.Add("X-Device-ID", Guid.NewGuid().ToString("D"));

        // Truncated/malformed multipart body that does not close the boundary.
        var content = new StringContent(
            "--testboundary\r\nContent-Disposition: form-data; name=\"file\"; filename=\"bad.pptx\"\r\n\r\nbroken",
            Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=testboundary");
        request.Content = content;

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, fakeService.CallCount);
    }

    [Fact]
    public async Task PerFileUploadExceedingMaxFileSize_Returns413WithProblemDetailsAndTraceId()
    {
        var fakeService = new StubConversionService();

        using var factory = CreateFactory(
            maxFileSizeBytes: 512,
            maxRequestBodySizeBytes: 8192,
            conversionService: fakeService);

        using var client = factory.CreateClient();
        byte[] oversizedFile = new byte[1024];
        Array.Fill(oversizedFile, (byte)'P');

        using var request = CreateMultipartPptxRequest(
            oversizedFile,
            Guid.NewGuid().ToString("D"));

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, fakeService.CallCount);

        string body = await response.Content.ReadAsStringAsync();
        using JsonDocument json = JsonDocument.Parse(body);
        JsonElement root = json.RootElement;

        Assert.Equal(413, root.GetProperty("status").GetInt32());
        Assert.True(
            root.TryGetProperty("traceId", out JsonElement traceIdElement) &&
            !string.IsNullOrWhiteSpace(traceIdElement.GetString()),
            "ProblemDetails response must include a non-empty traceId.");
    }

    [Fact]
    public async Task KestrelMultipartRequestBodyLimitExceeded_OnController_Returns413WithTraceId()
    {
        var fakeService = new StubConversionService();

        using var factory = CreateFactory(
            maxFileSizeBytes: 512,
            maxRequestBodySizeBytes: 1024,
            conversionService: fakeService);

        factory.UseKestrel(0);
        factory.StartServer();

        using var client = factory.CreateClient();
        byte[] oversizedPayload = new byte[4096];
        Array.Fill(oversizedPayload, (byte)'K');

        using var request = CreateMultipartPptxRequest(
            oversizedPayload,
            Guid.NewGuid().ToString("D"));

        using HttpResponseMessage response = await client.SendAsync(request);

        string body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.RequestEntityTooLarge,
            $"Expected 413 from Kestrel controller pipeline but got {(int)response.StatusCode}. Body: {body}");
        Assert.Equal(0, fakeService.CallCount);

        using JsonDocument json = JsonDocument.Parse(body);
        JsonElement root = json.RootElement;

        Assert.Equal(413, root.GetProperty("status").GetInt32());
        Assert.True(
            root.TryGetProperty("traceId", out JsonElement traceIdElement) &&
            !string.IsNullOrWhiteSpace(traceIdElement.GetString()),
            "ProblemDetails response must include a non-empty traceId.");
        Assert.DoesNotContain("BadHttpRequestException", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnhandledApplicationException_Returns500WithoutInternalDetailsAndWithTraceId()
    {
        const string sensitiveDetail = "SENSITIVE_INTERNAL_DB_CONNECTION_STRING";
        var fakeService = new StubConversionService
        {
            ExceptionToThrow = new InvalidOperationException(sensitiveDetail)
        };

        using var factory = CreateFactory(
            maxFileSizeBytes: 64 * 1024,
            maxRequestBodySizeBytes: 128 * 1024,
            conversionService: fakeService);

        using var client = factory.CreateClient();
        using var request = CreateMultipartPptxRequest(
            CreateValidPptxBytes(),
            Guid.NewGuid().ToString("D"));

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, fakeService.CallCount);

        string body = await response.Content.ReadAsStringAsync();
        using JsonDocument json = JsonDocument.Parse(body);
        JsonElement root = json.RootElement;

        Assert.Equal(500, root.GetProperty("status").GetInt32());
        Assert.True(
            root.TryGetProperty("traceId", out JsonElement traceIdElement) &&
            !string.IsNullOrWhiteSpace(traceIdElement.GetString()),
            "ProblemDetails response must include a non-empty traceId.");
        Assert.DoesNotContain(sensitiveDetail, body, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KestrelRequestBodyLimitExceeded_Returns413()
    {
        // TestServer in WebApplicationFactory does not enforce KestrelServerLimits.MaxRequestBodySize.
        // Host a real Kestrel server on an ephemeral loopback port to verify Kestrel's 413 enforcement.
        int port = GetAvailablePort();
        const long maxRequestBodySize = 1024;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options =>
        {
            options.ListenLocalhost(port);
            options.Limits.MaxRequestBodySize = maxRequestBodySize;
        });

        await using WebApplication app = builder.Build();
        app.MapPost("/upload-test", async (HttpContext context) =>
        {
            using var ms = new MemoryStream();
            await context.Request.Body.CopyToAsync(ms);
            return Results.Ok();
        });

        await app.StartAsync();

        try
        {
            using var httpClient = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}")
            };

            byte[] oversizedBody = new byte[4096];
            Array.Fill(oversizedBody, (byte)'B');

            using var content = new ByteArrayContent(oversizedBody);
            using HttpResponseMessage response = await httpClient.PostAsync("/upload-test", content);

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData(0, 138412032)]
    [InlineData(-1, 138412032)]
    [InlineData(136314880, 0)]
    [InlineData(136314880, -1)]
    [InlineData(138412033, 138412032)]
    public void UploadLimitsOptions_InvalidConfiguration_ThrowsInvalidOperationException(
        long maxFileSizeBytes,
        long maxRequestBodySizeBytes)
    {
        var options = new UploadLimitsOptions
        {
            MaxFileSizeBytes = maxFileSizeBytes,
            MaxRequestBodySizeBytes = maxRequestBodySizeBytes
        };

        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    private WebApplicationFactory<Program> CreateFactory(
        long maxFileSizeBytes,
        long maxRequestBodySizeBytes,
        IConversionService conversionService)
    {
        string uploadDirectory = Path.Combine(_rootDirectory, $"uploads_{Guid.NewGuid():N}");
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
                        ["UploadLimits:MaxFileSizeBytes"] = maxFileSizeBytes.ToString(),
                        ["UploadLimits:MaxRequestBodySizeBytes"] = maxRequestBodySizeBytes.ToString()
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

    private static HttpRequestMessage CreateMultipartPptxRequest(byte[] payload, string deviceId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/PDFStudio/pptx-to-pdf");
        request.Headers.Add("X-Device-ID", deviceId);

        var multipart = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(payload);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(fileContent, "file", "test.pptx");

        request.Content = multipart;
        return request;
    }

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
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

    private sealed class StubConversionService : IConversionService
    {
        public int CallCount { get; private set; }
        public Exception? ExceptionToThrow { get; set; }

        public async Task<string> ConvertPptxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            CallCount++;

            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            string outputDirectory = Path.Combine(
                Path.GetDirectoryName(Path.GetDirectoryName(inputPath)!)!,
                "converted_" + Path.GetFileName(Path.GetDirectoryName(inputPath)!).Replace("uploads_", string.Empty));

            // Use the sibling converted directory configured in StorageOptions if possible,
            // or fall back to the input directory's parent.
            string outputPath = Path.ChangeExtension(inputPath, ".pdf");
            await File.WriteAllBytesAsync(outputPath, Encoding.UTF8.GetBytes("%PDF-1.7\nStub"), cancellationToken);
            return outputPath;
        }

        public Task<string> ConvertDocxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            return ConvertPptxToPdfAsync(inputPath, cancellationToken);
        }
    }
}
