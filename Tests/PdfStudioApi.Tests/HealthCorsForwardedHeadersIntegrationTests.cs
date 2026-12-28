using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PdfStudioApi.ConversionService;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class HealthCorsForwardedHeadersIntegrationTests
{
    [Fact]
    public async Task Health_Returns200_WithoutCallingReadinessCheck()
    {
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck);
        using var client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, readinessCheck.CallCount);
    }

    [Fact]
    public async Task Ready_Returns200_WhenConversionEngineIsReady()
    {
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck);
        using var client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, readinessCheck.CallCount);
    }

    [Fact]
    public async Task Ready_Returns503_WhenConversionEngineIsNotReady_WithoutLeakingDetails()
    {
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(false));
        using var factory = CreateFactory(readinessCheck);
        using var client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("soffice", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cors_AllowedOrigin_ReceivesAllowOriginHeaderWithoutCredentials()
    {
        const string allowedOrigin = "https://app.pdfforge.example";
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck, allowedOrigins: [allowedOrigin]);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", allowedOrigin);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values));
        Assert.Contains(allowedOrigin, values);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task Cors_UnapprovedOrigin_DoesNotReceiveAllowOriginHeader()
    {
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck, allowedOrigins: ["https://app.pdfforge.example"]);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", "https://evil.example");

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Cors_PreflightOptions_SucceedsForApprovedOrigin_WithoutDeviceId()
    {
        const string allowedOrigin = "https://app.pdfforge.example";
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck, allowedOrigins: [allowedOrigin]);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Options, "/PDFStudio/pptx-to-pdf");
        request.Headers.Add("Origin", allowedOrigin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "Content-Type, X-Device-ID");

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var originValues));
        Assert.Contains(allowedOrigin, originValues);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Methods", out var methodValues));
        Assert.Contains("POST", string.Join(",", methodValues));
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Headers", out var headerValues));
        Assert.Contains("X-Device-ID", string.Join(",", headerValues), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConversionRequest_StillRequiresValidDeviceId_WithCorsConfigured()
    {
        const string allowedOrigin = "https://app.pdfforge.example";
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck, allowedOrigins: [allowedOrigin]);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/PDFStudio/pptx-to-pdf");
        request.Headers.Add("Origin", allowedOrigin);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ProductionHttpsMiddleware_DoesNotRedirectHttpRequests()
    {
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck, environment: "Production", httpsPort: "7298");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("X-Forwarded-Proto", "https");

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task DevelopmentHttpsMiddleware_RedirectsHttpToHttps()
    {
        var readinessCheck = new StubReadinessCheck(_ => Task.FromResult(true));
        using var factory = CreateFactory(readinessCheck, environment: "Development", httpsPort: "7298");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using HttpResponseMessage response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        Assert.Equal("https", response.Headers.Location!.Scheme);
        Assert.Equal(7298, response.Headers.Location.Port);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        StubReadinessCheck readinessCheck,
        string[]? allowedOrigins = null,
        string? environment = null,
        string? httpsPort = null)
    {
        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                if (!string.IsNullOrEmpty(environment))
                {
                    builder.UseEnvironment(environment);
                }

                if (!string.IsNullOrEmpty(httpsPort))
                {
                    builder.UseSetting("HTTPS_PORT", httpsPort);
                }

                builder.ConfigureAppConfiguration((_, configuration) =>
                {
                    var settings = new Dictionary<string, string?>
                    {
                        ["Storage:CleanupEnabled"] = "false"
                    };

                    if (!string.IsNullOrEmpty(httpsPort))
                    {
                        settings["HTTPS_PORT"] = httpsPort;
                    }

                    if (allowedOrigins is not null)
                    {
                        for (int i = 0; i < allowedOrigins.Length; i++)
                        {
                            settings[$"Cors:AllowedOrigins:{i}"] = allowedOrigins[i];
                        }
                    }

                    configuration.AddInMemoryCollection(settings);
                });

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConversionReadinessCheck>();
                    services.AddSingleton<IConversionReadinessCheck>(readinessCheck);
                });
            });
    }

    private sealed class StubReadinessCheck : IConversionReadinessCheck
    {
        private readonly Func<CancellationToken, Task<bool>> _responder;
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public StubReadinessCheck(Func<CancellationToken, Task<bool>> responder)
        {
            _responder = responder;
        }

        public Task<bool> IsReadyAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return _responder(cancellationToken);
        }
    }
}
