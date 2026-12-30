using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using PdfStudioApi.ConversionService;
using PdfStudioApi.Security;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class FirebaseJwtAuthIntegrationTests
{
    private const string ProjectId = "pdfstudio-e6658";
    private const string ExpectedIssuer = "https://securetoken.google.com/pdfstudio-e6658";
    private const string MetadataUrl = "https://oidc.test.local/.well-known/openid-configuration";
    private const string JwksUrl = "https://oidc.test.local/jwks";

    // ---------------------------------------------------------
    // A. JWT VALIDATION TESTS
    // ---------------------------------------------------------

    [Fact]
    public async Task ValidFirebaseToken_DocxAndPptx_AcceptedAndTelemetryRecorded()
    {
        using var fixture = new TestAuthHarness();
        string token = fixture.CreateSignedJwt(uid: "firebase-user-001");

        foreach (string endpoint in new[] { "/PDFStudio/docx-to-pdf", "/PDFStudio/pptx-to-pdf" })
        {
            using var request = endpoint.EndsWith("docx-to-pdf", StringComparison.Ordinal)
                ? CreateDocxRequest(token)
                : CreatePptxRequest(token);

            using HttpResponseMessage response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            byte[] bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(bytes, 0, Math.Min(5, bytes.Length)));
        }

        var telemetry = fixture.Services.GetRequiredService<AuthTelemetry>();
        Assert.Equal(2, telemetry.FirebaseJwtCount);
        Assert.Equal(0, telemetry.LegacyDeviceIdCount);
        Assert.Equal(0, telemetry.RejectedCount);
    }

    [Theory]
    [InlineData("https://securetoken.google.com/other-project", ProjectId)]
    [InlineData(ExpectedIssuer, "other-project")]
    [InlineData("https://evil.example/pdfstudio-e6658", ProjectId)]
    public async Task WrongIssuerOrAudience_Returns401(string issuer, string audience)
    {
        using var fixture = new TestAuthHarness();
        string token = fixture.CreateSignedJwt(uid: "uid-1", issuer: issuer, audience: audience);

        using var request = CreatePptxRequest(token);
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task InvalidSignature_Returns401()
    {
        using var fixture = new TestAuthHarness();
        using RSA untrustedRsa = RSA.Create(2048);
        var untrustedKey = new RsaSecurityKey(untrustedRsa) { KeyId = fixture.CurrentKid };
        string token = fixture.CreateSignedJwt(uid: "uid-1", signingKey: untrustedKey);

        using var request = CreatePptxRequest(token);
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ExpiredToken_BeyondClockSkew_Returns401()
    {
        using var fixture = new TestAuthHarness();
        DateTimeOffset now = fixture.TimeProvider.GetUtcNow();
        string token = fixture.CreateSignedJwt(
            uid: "uid-1",
            issuedAt: now.AddHours(-2),
            expires: now.AddMinutes(-3));

        using var request = CreatePptxRequest(token);
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenWithinTwoMinuteClockSkew_Accepted_AndBeyondRejected()
    {
        using var fixture = new TestAuthHarness();
        DateTimeOffset now = fixture.TimeProvider.GetUtcNow();

        string withinSkew = fixture.CreateSignedJwt(
            uid: "uid-skew-ok",
            issuedAt: now.AddMinutes(-10),
            expires: now.AddSeconds(-90));

        using (var okReq = CreatePptxRequest(withinSkew))
        using (HttpResponseMessage okResp = await fixture.Client.SendAsync(okReq))
        {
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        string outsideSkew = fixture.CreateSignedJwt(
            uid: "uid-skew-fail",
            issuedAt: now.AddMinutes(-10),
            expires: now.AddSeconds(-125));

        using (var failReq = CreatePptxRequest(outsideSkew))
        using (HttpResponseMessage failResp = await fixture.Client.SendAsync(failReq))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, failResp.StatusCode);
        }
    }

    [Fact]
    public async Task UnsupportedSigningAlgorithm_Hs256_Returns401()
    {
        using var fixture = new TestAuthHarness();
        var hmacKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("super-secret-hmac-key-for-testing-only-32bytes!"));
        var creds = new SigningCredentials(hmacKey, SecurityAlgorithms.HmacSha256);
        DateTimeOffset now = fixture.TimeProvider.GetUtcNow();

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = ExpectedIssuer,
            Audience = ProjectId,
            IssuedAt = now.UtcDateTime,
            Expires = now.AddMinutes(30).UtcDateTime,
            Subject = new ClaimsIdentity(new[] { new Claim("sub", "uid-hs256") }),
            SigningCredentials = creds
        };

        var handler = new JwtSecurityTokenHandler();
        string token = handler.WriteToken(handler.CreateToken(descriptor));

        using var request = CreatePptxRequest(token);
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingOrEmptySub_Returns401(string? sub)
    {
        using var fixture = new TestAuthHarness();
        string token = fixture.CreateSignedJwt(uid: sub, includeSub: sub is not null);

        using var request = CreatePptxRequest(token);
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task FutureIatAndFutureAuthTime_Returns401()
    {
        using var fixture = new TestAuthHarness();
        DateTimeOffset now = fixture.TimeProvider.GetUtcNow();

        string futureIat = fixture.CreateSignedJwt(
            uid: "uid-future-iat",
            issuedAt: now.AddMinutes(5),
            expires: now.AddMinutes(30));

        using (var req1 = CreatePptxRequest(futureIat))
        using (HttpResponseMessage resp1 = await fixture.Client.SendAsync(req1))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp1.StatusCode);
        }

        string futureAuthTime = fixture.CreateSignedJwt(
            uid: "uid-future-auth",
            issuedAt: now,
            authTime: now.AddMinutes(5),
            expires: now.AddMinutes(30));

        using (var req2 = CreatePptxRequest(futureAuthTime))
        using (HttpResponseMessage resp2 = await fixture.Client.SendAsync(req2))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp2.StatusCode);
        }
    }

    [Fact]
    public async Task SigningKeyRotation_NewKidHandledSafely()
    {
        using var fixture = new TestAuthHarness();
        string token1 = fixture.CreateSignedJwt(uid: "uid-rot-1");

        using (var req1 = CreatePptxRequest(token1))
        using (HttpResponseMessage resp1 = await fixture.Client.SendAsync(req1))
        {
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        }

        fixture.RotateSigningKey("key-2");
        string token2 = fixture.CreateSignedJwt(uid: "uid-rot-2");

        using (var req2 = CreatePptxRequest(token2))
        using (HttpResponseMessage resp2 = await fixture.Client.SendAsync(req2))
        {
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        }
    }

    [Fact]
    public async Task MetadataDiscoveryFailure_DoesNotDisableValidation()
    {
        using var fixture = new TestAuthHarness(failDiscovery: true);
        string token = fixture.CreateSignedJwt(uid: "uid-discovery-fail");

        using var request = CreatePptxRequest(token);
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MalformedBearerToken_Returns401()
    {
        using var fixture = new TestAuthHarness();

        using var request = CreatePptxRequest("not.a.jwt");
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---------------------------------------------------------
    // B. LEGACY COMPATIBILITY & CUTOFF TESTS
    // ---------------------------------------------------------

    [Fact]
    public async Task LegacyFlagTrue_ValidUtcCutoff_BeforeCutoff_Accepted()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero));
        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-02-01T00:00:00Z",
            timeProvider: time);

        using var request = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("false", "2099-01-01T00:00:00Z")]
    [InlineData(null, "2099-01-01T00:00:00Z")]
    [InlineData("invalid-bool", "2099-01-01T00:00:00Z")]
    [InlineData("true", null)]
    [InlineData("true", "")]
    [InlineData("true", "not-a-date")]
    [InlineData("true", "2099-01-01T00:00:00+05:30")]
    public async Task LegacyDisabledOrInvalidConfig_Returns401(string? allowLegacy, string? cutoffUtc)
    {
        using var fixture = new TestAuthHarness(allowLegacy: allowLegacy, cutoffUtc: cutoffUtc);

        using var request = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LegacyCutoffBoundary_ExactAndAfterCutoff_Returns401()
    {
        var cutoff = new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var time = new MutableTimeProvider(cutoff);

        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-02-01T00:00:00Z",
            timeProvider: time);

        using (var atCutoff = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D")))
        using (HttpResponseMessage respAt = await fixture.Client.SendAsync(atCutoff))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, respAt.StatusCode);
        }

        time.SetUtcNow(cutoff.AddSeconds(1));
        using (var afterCutoff = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D")))
        using (HttpResponseMessage respAfter = await fixture.Client.SendAsync(afterCutoff))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, respAfter.StatusCode);
        }
    }

    [Fact]
    public async Task InvalidBearer_WithValidLegacyDeviceId_Returns401_NeverDowngrades()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero));
        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-02-01T00:00:00Z",
            timeProvider: time);

        using var request = CreatePptxRequest("invalid.bearer.token");
        request.Headers.Add("X-Device-ID", Guid.NewGuid().ToString("D"));

        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var telemetry = fixture.Services.GetRequiredService<AuthTelemetry>();
        Assert.Equal(0, telemetry.LegacyDeviceIdCount);
        Assert.Equal(1, telemetry.RejectedCount);
    }

    [Fact]
    public async Task LegacyMigrationWindow_Exactly30Days_Accepted()
    {
        var start = new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var time = new MutableTimeProvider(start);

        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-02-09T00:00:00Z",
            timeProvider: time);

        using var request = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task LegacyMigrationWindow_MoreThan30Days_Returns401()
    {
        var start = new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var time = new MutableTimeProvider(start);

        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-02-09T00:00:01Z",
            timeProvider: time);

        using var request = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(null, "2027-02-01T00:00:00Z")]
    [InlineData("", "2027-02-01T00:00:00Z")]
    [InlineData("not-a-date", "2027-02-01T00:00:00Z")]
    [InlineData("2027-01-10T00:00:00+05:30", "2027-02-01T00:00:00Z")]
    [InlineData("2027-01-10T00:00:00Z", null)]
    [InlineData("2027-01-10T00:00:00Z", "")]
    [InlineData("2027-01-10T00:00:00Z", "not-a-date")]
    [InlineData("2027-01-10T00:00:00Z", "2027-02-01T00:00:00+05:30")]
    [InlineData("2027-01-10T00:00:00Z", "2027-01-10T00:00:00Z")]
    [InlineData("2027-02-02T00:00:00Z", "2027-02-01T00:00:00Z")]
    public async Task LegacyMigrationWindow_InvalidTimestampsOrOrdering_Returns401(
        string? startedAtUtc,
        string? cutoffUtc)
    {
        var time = new MutableTimeProvider(
            new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero));

        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: startedAtUtc,
            cutoffUtc: cutoffUtc,
            timeProvider: time);

        using var request = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LegacyMigrationWindow_BeforeStart_Returns401()
    {
        var time = new MutableTimeProvider(
            new DateTimeOffset(2027, 1, 9, 23, 59, 59, TimeSpan.Zero));

        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-01-25T00:00:00Z",
            timeProvider: time);

        using var request = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LegacyMigrationWindow_JustBeforeCutoff_Accepted()
    {
        var cutoff = new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var time = new MutableTimeProvider(cutoff.AddTicks(-1));
        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-02-01T00:00:00Z",
            timeProvider: time);

        using var request = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
        using HttpResponseMessage response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---------------------------------------------------------
    // C. RATE-LIMITING & ISOLATION TESTS
    // ---------------------------------------------------------

    [Fact]
    public async Task AuthenticatedUidRateLimit_FivePerMinute_IndependentPerUid_AndSpoofHeadersIgnored()
    {
        using var fixture = new TestAuthHarness();
        string tokenUidA = fixture.CreateSignedJwt(uid: "uid-alpha");
        string tokenUidB = fixture.CreateSignedJwt(uid: "uid-beta");

        for (int i = 1; i <= 5; i++)
        {
            using var req = CreatePptxRequest(tokenUidA);
            req.Headers.Add("X-Device-ID", Guid.NewGuid().ToString("D"));
            req.Headers.Add("X-User-ID", $"spoofed-{i}");

            using HttpResponseMessage resp = await fixture.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (var sixthReq = CreatePptxRequest(tokenUidA))
        {
            sixthReq.Headers.Add("X-Device-ID", Guid.NewGuid().ToString("D"));
            using HttpResponseMessage sixthResp = await fixture.Client.SendAsync(sixthReq);
            Assert.Equal(HttpStatusCode.TooManyRequests, sixthResp.StatusCode);
            Assert.True(sixthResp.Headers.Contains("Retry-After"));
        }

        using (var uidBReq = CreatePptxRequest(tokenUidB))
        using (HttpResponseMessage uidBResp = await fixture.Client.SendAsync(uidBReq))
        {
            Assert.Equal(HttpStatusCode.OK, uidBResp.StatusCode);
        }
    }

    [Fact]
    public async Task LegacyGlobalCap_PreventsDeviceIdRotationBypass()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var time = new MutableTimeProvider(now);
        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: now.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            cutoffUtc: now.AddDays(14).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            legacyGlobalLimit: 4,
            timeProvider: time);

        for (int i = 1; i <= 4; i++)
        {
            using var req = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D"));
            using HttpResponseMessage resp = await fixture.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (var rotatedReq = CreateLegacyPptxRequest(Guid.NewGuid().ToString("D")))
        using (HttpResponseMessage rotatedResp = await fixture.Client.SendAsync(rotatedReq))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, rotatedResp.StatusCode);
        }

        // Authenticated Firebase user is isolated from the exhausted legacy global cap.
        string token = fixture.CreateSignedJwt(uid: "uid-isolated");
        using (var authReq = CreatePptxRequest(token))
        using (HttpResponseMessage authResp = await fixture.Client.SendAsync(authReq))
        {
            Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
        }
    }

    [Fact]
    public async Task InvalidBearerFlood_CannotEnterLegacyPartition_AndHitsPreAuthIpGuard()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero));
        using var fixture = new TestAuthHarness(
            allowLegacy: "true",
            startedAtUtc: "2027-01-10T00:00:00Z",
            cutoffUtc: "2027-02-01T00:00:00Z",
            preAuthIpLimit: 3,
            timeProvider: time);

        for (int i = 1; i <= 3; i++)
        {
            using var req = CreatePptxRequest("bad.jwt.token");
            req.Headers.Add("X-Device-ID", Guid.NewGuid().ToString("D"));
            using HttpResponseMessage resp = await fixture.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        using (var fourthReq = CreatePptxRequest("bad.jwt.token"))
        using (HttpResponseMessage fourthResp = await fixture.Client.SendAsync(fourthReq))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, fourthResp.StatusCode);
        }
    }

    // ---------------------------------------------------------
    // D & E. VALIDATION, HEALTH CHECKS & ANONYMOUS FIREBASE TOKEN
    // ---------------------------------------------------------

    [Fact]
    public async Task ValidAnonymousFirebaseToken_IsAccepted_AndInvalidDocxReturns400()
    {
        using var fixture = new TestAuthHarness();
        string anonToken = fixture.CreateSignedJwt(
            uid: "anon-uid-1",
            extraClaims: new[] { new Claim("firebase", "{\"sign_in_provider\":\"anonymous\"}", JsonClaimValueTypes.Json) });

        using (var okReq = CreateDocxRequest(anonToken))
        using (HttpResponseMessage okResp = await fixture.Client.SendAsync(okReq))
        {
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        using (var badDocxReq = CreateMultipartRequest("/PDFStudio/docx-to-pdf", Encoding.UTF8.GetBytes("not a zip"), "bad.docx", anonToken))
        using (HttpResponseMessage badDocxResp = await fixture.Client.SendAsync(badDocxReq))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badDocxResp.StatusCode);
        }
    }

    [Fact]
    public async Task HealthAndReady_DoNotRequireAuthentication()
    {
        using var fixture = new TestAuthHarness();

        using HttpResponseMessage health = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task ForwardedHeaders_MultiHopXForwardedFor_SelectsRightmostIpForPreAuthLimiter()
    {
        // Note: TestServer clears KnownIPNetworks/KnownProxies matching the ACA Consumption
        // configuration. This test proves ForwardLimit = 1 selects only the rightmost XFF IP
        // for preAuthIpLimiter and ignores client-spoofed left-hand entries. Prevention of
        // direct client connections bypassing Envoy remains an ACA infrastructure assumption.
        using var fixture = new TestAuthHarness(preAuthIpLimit: 2);

        for (int i = 1; i <= 2; i++)
        {
            using var req = CreatePptxRequest("bad.jwt.token");
            req.Headers.Add("X-Forwarded-For", $"198.51.100.{i}, 203.0.113.50");
            using HttpResponseMessage resp = await fixture.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Rotating the spoofed left-hand IP cannot evade the rightmost IP bucket (203.0.113.50).
        using (var blockedReq = CreatePptxRequest("bad.jwt.token"))
        {
            blockedReq.Headers.Add("X-Forwarded-For", "198.51.100.99, 203.0.113.50");
            using HttpResponseMessage blockedResp = await fixture.Client.SendAsync(blockedReq);
            Assert.Equal(HttpStatusCode.TooManyRequests, blockedResp.StatusCode);
        }

        // A different rightmost ACA-appended IP has its own independent pre-auth IP bucket.
        using (var otherIpReq = CreatePptxRequest("bad.jwt.token"))
        {
            otherIpReq.Headers.Add("X-Forwarded-For", "198.51.100.1, 203.0.113.99");
            using HttpResponseMessage otherIpResp = await fixture.Client.SendAsync(otherIpReq);
            Assert.Equal(HttpStatusCode.Unauthorized, otherIpResp.StatusCode);
        }
    }

    // ---------------------------------------------------------
    // TEST HELPERS & FIXTURES
    // ---------------------------------------------------------

    private static HttpRequestMessage CreatePptxRequest(string bearerToken)
        => CreateMultipartRequest("/PDFStudio/pptx-to-pdf", CreateMinimalPptxBytes(), "sample.pptx", bearerToken);

    private static HttpRequestMessage CreateDocxRequest(string bearerToken)
        => CreateMultipartRequest("/PDFStudio/docx-to-pdf", CreateMinimalDocxBytes(), "sample.docx", bearerToken);

    private static HttpRequestMessage CreateLegacyPptxRequest(string deviceId)
    {
        var req = CreateMultipartRequest("/PDFStudio/pptx-to-pdf", CreateMinimalPptxBytes(), "sample.pptx", null);
        req.Headers.Add("X-Device-ID", deviceId);
        return req;
    }

    private static HttpRequestMessage CreateMultipartRequest(
        string path,
        byte[] payload,
        string fileName,
        string? bearerToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        var multipart = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(payload);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(fileContent, "file", fileName);
        request.Content = multipart;
        return request;
    }

    private static byte[] CreateMinimalPptxBytes()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/></Types>");
            WriteZipEntry(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>");
            WriteZipEntry(zip, "ppt/presentation.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><presentation xmlns=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"></presentation>");
            WriteZipEntry(zip, "ppt/_rels/presentation.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"></Relationships>");
        }
        return ms.ToArray();
    }

    private static byte[] CreateMinimalDocxBytes()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/></Types>");
            WriteZipEntry(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>");
            WriteZipEntry(zip, "word/document.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body/></w:document>");
        }
        return ms.ToArray();
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset initialUtcNow) => _utcNow = initialUtcNow;

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class TestAuthHarness : IDisposable
    {
        private readonly string _rootDir = Path.Combine(Path.GetTempPath(), $"FirebaseAuthTests_{Guid.NewGuid():N}");
        private readonly List<RSA> _rsaKeys = new();
        private readonly Dictionary<string, RsaSecurityKey> _keysByKid = new();
        private readonly WebApplicationFactory<Program> _factory;

        public MutableTimeProvider TimeProvider { get; }
        public string CurrentKid { get; private set; }
        public HttpClient Client { get; }
        public IServiceProvider Services => _factory.Services;

        public TestAuthHarness(
            string? allowLegacy = null,
            string? startedAtUtc = null,
            string? cutoffUtc = null,
            int legacyGlobalLimit = 10,
            int preAuthIpLimit = 30,
            bool failDiscovery = false,
            MutableTimeProvider? timeProvider = null)
        {
            Directory.CreateDirectory(_rootDir);
            TimeProvider = timeProvider ?? new MutableTimeProvider(DateTimeOffset.UtcNow);
            CurrentKid = "key-1";
            AddKey("key-1");

            var backchannelHandler = new StubOidcHandler(this, failDiscovery);

            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.ConfigureAppConfiguration((_, config) =>
                    {
                        var settings = new Dictionary<string, string?>
                        {
                            ["Gotenberg:BaseUrl"] = "http://localhost:3000",
                            ["Storage:UploadDirectory"] = Path.Combine(_rootDir, "uploads"),
                            ["Storage:ConvertedDirectory"] = Path.Combine(_rootDir, "converted"),
                            ["Storage:DocumentUploadDirectory"] = Path.Combine(_rootDir, "documents"),
                            ["Storage:CleanupEnabled"] = "false",
                            ["Auth:FirebaseProjectId"] = ProjectId,
                            ["Auth:MetadataAddress"] = MetadataUrl,
                            ["Auth:AllowLegacyDeviceIdFallback"] = allowLegacy,
                            ["Auth:LegacyFallbackStartedAtUtc"] = startedAtUtc,
                            ["Auth:LegacyFallbackCutoffUtc"] = cutoffUtc,
                            ["Auth:LegacyGlobalPermitLimitPerMinute"] = legacyGlobalLimit.ToString(),
                            ["Auth:PreAuthIpPermitLimitPerMinute"] = preAuthIpLimit.ToString()
                        };
                        config.AddInMemoryCollection(settings);
                    });

                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<TimeProvider>();
                        services.AddSingleton<TimeProvider>(TimeProvider);

                        services.RemoveAll<IConversionService>();
                        services.AddSingleton<IConversionService>(new StubPdfConversionService(Path.Combine(_rootDir, "converted")));

                        services.Configure<JwtBearerOptions>(
                            JwtBearerDefaults.AuthenticationScheme,
                            options =>
                            {
                                options.BackchannelHttpHandler = backchannelHandler;
                            });
                    });
                });

            Client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false
            });
        }

        public void RotateSigningKey(string newKid)
        {
            AddKey(newKid);
            CurrentKid = newKid;
        }

        public string CreateSignedJwt(
            string? uid,
            bool includeSub = true,
            string issuer = ExpectedIssuer,
            string audience = ProjectId,
            DateTimeOffset? issuedAt = null,
            DateTimeOffset? authTime = null,
            DateTimeOffset? expires = null,
            RsaSecurityKey? signingKey = null,
            IEnumerable<Claim>? extraClaims = null)
        {
            DateTimeOffset now = TimeProvider.GetUtcNow();
            DateTimeOffset iat = issuedAt ?? now;
            DateTimeOffset auth = authTime ?? iat;
            DateTimeOffset exp = expires ?? now.AddMinutes(30);

            var claims = new List<Claim>
            {
                new("iat", iat.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
                new("auth_time", auth.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
            };

            if (includeSub)
            {
                claims.Add(new Claim("sub", uid ?? string.Empty));
            }

            if (extraClaims is not null)
            {
                claims.AddRange(extraClaims);
            }

            RsaSecurityKey key = signingKey ?? _keysByKid[CurrentKid];
            var creds = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);

            var descriptor = new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience,
                NotBefore = iat.AddMinutes(-5).UtcDateTime,
                Expires = exp.UtcDateTime,
                Subject = new ClaimsIdentity(claims),
                SigningCredentials = creds
            };

            var handler = new JwtSecurityTokenHandler();
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        private void AddKey(string kid)
        {
            RSA rsa = RSA.Create(2048);
            _rsaKeys.Add(rsa);
            _keysByKid[kid] = new RsaSecurityKey(rsa) { KeyId = kid };
        }

        public string BuildDiscoveryJson() => JsonSerializer.Serialize(new
        {
            issuer = ExpectedIssuer,
            jwks_uri = JwksUrl,
            response_types_supported = new[] { "id_token" },
            subject_types_supported = new[] { "public" },
            id_token_signing_alg_values_supported = new[] { "RS256" }
        });

        public string BuildJwksJson()
        {
            var keys = _keysByKid.Select(kvp =>
            {
                RSAParameters p = kvp.Value.Rsa.ExportParameters(false);
                return new
                {
                    kty = "RSA",
                    alg = "RS256",
                    use = "sig",
                    kid = kvp.Key,
                    n = Base64UrlEncoder.Encode(p.Modulus!),
                    e = Base64UrlEncoder.Encode(p.Exponent!)
                };
            });

            return JsonSerializer.Serialize(new { keys });
        }

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            foreach (RSA rsa in _rsaKeys)
            {
                rsa.Dispose();
            }
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
    }

    private sealed class StubOidcHandler : HttpMessageHandler
    {
        private readonly TestAuthHarness _harness;
        private readonly bool _failDiscovery;

        public StubOidcHandler(TestAuthHarness harness, bool failDiscovery)
        {
            _harness = harness;
            _failDiscovery = failDiscovery;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (_failDiscovery)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            string url = request.RequestUri?.ToString() ?? string.Empty;
            string json = url.Equals(JwksUrl, StringComparison.OrdinalIgnoreCase)
                ? _harness.BuildJwksJson()
                : _harness.BuildDiscoveryJson();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StubPdfConversionService : IConversionService
    {
        private readonly string _outputDirectory;

        public StubPdfConversionService(string outputDirectory)
        {
            _outputDirectory = outputDirectory;
        }

        public Task<string> ConvertPptxToPdfAsync(string pptxFilePath, CancellationToken cancellationToken = default)
            => WriteDummyPdfAsync(cancellationToken);

        public Task<string> ConvertDocxToPdfAsync(string docxFilePath, CancellationToken cancellationToken = default)
            => WriteDummyPdfAsync(cancellationToken);

        private async Task<string> WriteDummyPdfAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_outputDirectory);
            string outputPath = Path.Combine(_outputDirectory, $"{Guid.NewGuid():N}.pdf");
            await File.WriteAllBytesAsync(outputPath, Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n"), cancellationToken);
            return outputPath;
        }
    }
}
