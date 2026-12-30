using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class DeviceRateLimitIntegrationTests : IDisposable
{
    private readonly string _rootDirectory = Path.Combine(
        Path.GetTempPath(),
        $"DeviceRateLimitTests_{Guid.NewGuid():N}");

    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public DeviceRateLimitIntegrationTests()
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

                        ["Concurrency:PermitLimit"] = "1",
                        ["Concurrency:QueueLimit"] = "2"
                    };

                    configuration.AddInMemoryCollection(settings);
                });
            });

        _client = _factory.CreateClient(
            new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false
            });
    }

    // ---------------------------------------------------------
    // TEST 1: Missing device ID must be rejected.
    // ---------------------------------------------------------

    [Fact]
    public async Task MissingDeviceId_ReturnsBadRequest()
    {
        using var request = CreateRequest(
            "/PDFStudio/pptx-to-pdf");

        using HttpResponseMessage response =
            await _client.SendAsync(request);

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // ---------------------------------------------------------
    // TEST 2: Malformed device ID must be rejected.
    // ---------------------------------------------------------

    [Fact]
    public async Task MalformedDeviceId_ReturnsBadRequest()
    {
        using var request = CreateRequest(
            "/PDFStudio/pptx-to-pdf",
            "not-a-valid-guid");

        using HttpResponseMessage response =
            await _client.SendAsync(request);

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // ---------------------------------------------------------
    // TEST 3: Legacy DOCX allows two requests per device per minute.
    // The third request must receive HTTP 429.
    // ---------------------------------------------------------

    [Fact]
    public async Task DocxConversion_AllowsFiveRequestsAndRejectsSixth()
    {
        string deviceId = Guid.NewGuid().ToString("D");

        for (int i = 1; i <= 2; i++)
        {
            using var request = CreateRequest(
                "/PDFStudio/docx-to-pdf",
                deviceId);

            using HttpResponseMessage response =
                await _client.SendAsync(request);

            Assert.NotEqual(
                HttpStatusCode.TooManyRequests,
                response.StatusCode);
        }

        using var thirdRequest = CreateRequest(
            "/PDFStudio/docx-to-pdf",
            deviceId);

        using HttpResponseMessage thirdResponse =
            await _client.SendAsync(thirdRequest);

        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            thirdResponse.StatusCode);
    }

    // ---------------------------------------------------------
    // TEST 4: Legacy PPTX allows two requests per device per minute.
    // The third request must receive HTTP 429.
    // ---------------------------------------------------------

    [Fact]
    public async Task PptxConversion_AllowsFiveRequestsAndRejectsSixth()
    {
        string deviceId = Guid.NewGuid().ToString("D");

        for (int i = 1; i <= 2; i++)
        {
            using var request = CreateRequest(
                "/PDFStudio/pptx-to-pdf",
                deviceId);

            using HttpResponseMessage response =
                await _client.SendAsync(request);

            Assert.NotEqual(
                HttpStatusCode.TooManyRequests,
                response.StatusCode);
        }

        using var thirdRequest = CreateRequest(
            "/PDFStudio/pptx-to-pdf",
            deviceId);

        using HttpResponseMessage thirdResponse =
            await _client.SendAsync(thirdRequest);

        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            thirdResponse.StatusCode);
    }

    // ---------------------------------------------------------
    // TEST 5: Different devices must have independent limits.
    // Exhausting Device A must not affect Device B.
    // ---------------------------------------------------------

    [Fact]
    public async Task DeviceRateLimit_IsolatedBetweenDevices()
    {
        string deviceA = Guid.NewGuid().ToString("D");
        string deviceB = Guid.NewGuid().ToString("D");

        // Exhaust Device A's allowance.
        for (int i = 1; i <= 2; i++)
        {
            using var request = CreateRequest(
                "/PDFStudio/pptx-to-pdf",
                deviceA);

            using HttpResponseMessage response =
                await _client.SendAsync(request);

            Assert.NotEqual(
                HttpStatusCode.TooManyRequests,
                response.StatusCode);
        }

        // Device A's third request must be rejected.
        using var deviceARequest = CreateRequest(
            "/PDFStudio/pptx-to-pdf",
            deviceA);

        using HttpResponseMessage deviceAResponse =
            await _client.SendAsync(deviceARequest);

        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            deviceAResponse.StatusCode);

        // Device B must still have its own allowance.
        using var deviceBRequest = CreateRequest(
            "/PDFStudio/pptx-to-pdf",
            deviceB);

        using HttpResponseMessage deviceBResponse =
            await _client.SendAsync(deviceBRequest);

        Assert.NotEqual(
            HttpStatusCode.TooManyRequests,
            deviceBResponse.StatusCode);
    }

    // ---------------------------------------------------------
    // TEST 6: Rate-limit rejection should include Retry-After
    // when the limiter supplies retry metadata.
    // ---------------------------------------------------------

    [Fact]
    public async Task RateLimitRejection_IncludesRetryAfterHeader()
    {
        string deviceId = Guid.NewGuid().ToString("D");

        for (int i = 1; i <= 2; i++)
        {
            using var request = CreateRequest(
                "/PDFStudio/pptx-to-pdf",
                deviceId);

            using HttpResponseMessage response =
                await _client.SendAsync(request);

            Assert.NotEqual(
                HttpStatusCode.TooManyRequests,
                response.StatusCode);
        }

        using var thirdRequest = CreateRequest(
            "/PDFStudio/pptx-to-pdf",
            deviceId);

        using HttpResponseMessage thirdResponse =
            await _client.SendAsync(thirdRequest);

        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            thirdResponse.StatusCode);

        Assert.True(
            thirdResponse.Headers.Contains("Retry-After"),
            "Expected Retry-After header on rate-limit rejection.");
    }

    // ---------------------------------------------------------
    // TEST HELPERS
    // ---------------------------------------------------------

    private static HttpRequestMessage CreateRequest(
        string endpoint,
        string? deviceId = null)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            endpoint);

        if (deviceId != null)
        {
            request.Headers.Add(
                "X-Device-ID",
                deviceId);
        }

        return request;
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();

        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(
                _rootDirectory,
                recursive: true);
        }
    }
}
