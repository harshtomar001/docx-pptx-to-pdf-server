using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using PdfStudioApi.Configuration;
using PdfStudioApi.ConversionService;
using PdfStudioApi.Security;
using PdfStudioApi.Storage;
using PdfStudioApi.Validation;

var builder = WebApplication.CreateBuilder(args);
// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi

builder.Services.AddOpenApi();
builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            static bool IsPayloadTooLargeModelError(
                Microsoft.AspNetCore.Mvc.ModelBinding.ModelError error)
            {
                if (error.Exception is BadHttpRequestException badHttpRequest &&
                    badHttpRequest.StatusCode == StatusCodes.Status413PayloadTooLarge)
                {
                    return true;
                }

                if (error.Exception is InvalidDataException invalidData &&
                    invalidData.Message.StartsWith("Multipart body length limit ", StringComparison.OrdinalIgnoreCase) &&
                    invalidData.Message.EndsWith(" exceeded.", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (error.ErrorMessage.Contains("Request body too large", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (error.ErrorMessage.Contains("Multipart body length limit ", StringComparison.OrdinalIgnoreCase) &&
                    error.ErrorMessage.Contains(" exceeded.", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                return false;
            }

            bool isMultipartTooLarge = context.ModelState.Values
                .SelectMany(entry => entry.Errors)
                .Any(IsPayloadTooLargeModelError);

            string traceId = System.Diagnostics.Activity.Current?.TraceId.ToString()
                             ?? context.HttpContext.TraceIdentifier;

            if (isMultipartTooLarge)
            {
                var logger = context.HttpContext.RequestServices
                    .GetRequiredService<ILogger<Program>>();

                logger.LogWarning(
                    "Multipart request body exceeded configured upload limit. RequestId: {RequestId}, Path: {Path}",
                    traceId,
                    context.HttpContext.Request.Path
                );

                var problemDetails = new Microsoft.AspNetCore.Mvc.ProblemDetails
                {
                    Status = StatusCodes.Status413PayloadTooLarge,
                    Title = "Payload too large.",
                    Detail = "The request body exceeds the maximum allowed size.",
                    Extensions =
                    {
                        ["traceId"] = traceId
                    }
                };

                return new Microsoft.AspNetCore.Mvc.ObjectResult(problemDetails)
                {
                    StatusCode = StatusCodes.Status413PayloadTooLarge
                };
            }

            var problemDetailsFactory = context.HttpContext.RequestServices
                .GetRequiredService<Microsoft.AspNetCore.Mvc.Infrastructure.ProblemDetailsFactory>();

            var validationProblem = problemDetailsFactory.CreateValidationProblemDetails(
                context.HttpContext,
                context.ModelState
            );

            return new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(validationProblem);
        };
    });
builder.Services.AddProblemDetails();

builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<IConfiguration>()
        .GetSection(UploadLimitsOptions.SectionName)
        .Get<UploadLimitsOptions>() ?? new UploadLimitsOptions();

    options.Validate();
    return options;
});

var storageOptions = builder.Configuration
    .GetSection(StorageOptions.SectionName)
    .Get<StorageOptions>() ?? new StorageOptions();

storageOptions.Validate();

var storagePaths = new StoragePaths(
    storageOptions,
    builder.Environment.ContentRootPath
);

storagePaths.EnsureDirectoriesExist();

builder.Services.AddSingleton(storageOptions);
builder.Services.AddSingleton(storagePaths);
builder.Services.AddSingleton<ActiveFileRegistry>();
builder.Services.AddHostedService<TemporaryFileCleanupService>();

var gotenbergOptions = builder.Configuration
    .GetSection(GotenbergOptions.SectionName)
    .Get<GotenbergOptions>() ?? new GotenbergOptions();

gotenbergOptions.Validate();

builder.Services.AddSingleton(gotenbergOptions);


var concurrencyOptions = builder.Configuration
    .GetSection(ConcurrencyOptions.SectionName)
    .Get<ConcurrencyOptions>() ?? new ConcurrencyOptions();

concurrencyOptions.Validate();

builder.Services.AddSingleton(concurrencyOptions);

builder.Services.TryAddSingleton(TimeProvider.System);

builder.Services.AddSingleton(sp => AuthOptions.Load(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<AuthTelemetry>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();

builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<AuthOptions>((options, authOptions) =>
    {
        options.Authority = authOptions.ExpectedIssuer;
        if (!string.IsNullOrWhiteSpace(authOptions.MetadataAddress))
        {
            options.MetadataAddress = authOptions.MetadataAddress;
        }

        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = authOptions.ExpectedIssuer,
            ValidateAudience = true,
            ValidAudience = authOptions.ExpectedAudience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 },
            ClockSkew = TimeSpan.FromMinutes(2)
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                string? sub = context.Principal?.FindFirst("sub")?.Value
                              ?? context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

                if (string.IsNullOrWhiteSpace(sub))
                {
                    context.Fail("Missing or empty sub claim.");
                    return Task.CompletedTask;
                }

                TimeProvider timeProvider = context.HttpContext.RequestServices
                    .GetRequiredService<TimeProvider>();
                long maxAllowedUnix = timeProvider.GetUtcNow().AddMinutes(2).ToUnixTimeSeconds();

                Claim? iatClaim = context.Principal?.FindFirst("iat");
                if (iatClaim is not null &&
                    (!long.TryParse(iatClaim.Value, out long iatUnix) || iatUnix > maxAllowedUnix))
                {
                    context.Fail("Invalid or future iat claim.");
                    return Task.CompletedTask;
                }

                Claim? authTimeClaim = context.Principal?.FindFirst("auth_time");
                if (authTimeClaim is not null &&
                    (!long.TryParse(authTimeClaim.Value, out long authTimeUnix) || authTimeUnix > maxAllowedUnix))
                {
                    context.Fail("Invalid or future auth_time claim.");
                    return Task.CompletedTask;
                }

                context.HttpContext.Items["VerifiedFirebaseUid"] = sub;
                context.HttpContext.Items["AuthMode"] = AuthTelemetry.ModeFirebaseJwt;
                return Task.CompletedTask;
            },
            OnAuthenticationFailed = context =>
            {
                context.HttpContext.Items["JwtAuthFailure"] = "invalid_token";
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddSingleton(sp =>
{
    var authOptions = sp.GetRequiredService<AuthOptions>();
    return PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        string ipKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            $"preauth-ip:{ipKey}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = authOptions.PreAuthIpPermitLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Existing concurrency limiter — preserve unchanged.
    options.AddConcurrencyLimiter("conversion", limiterOptions =>
    {
        limiterOptions.PermitLimit = concurrencyOptions.PermitLimit;
        limiterOptions.QueueLimit = concurrencyOptions.QueueLimit;
        limiterOptions.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });

    // Return Retry-After when the rate limit is exceeded.
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(
                MetadataName.RetryAfter,
                out TimeSpan retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
                    .ToString();
        }

        await Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Rate limit exceeded.",
            detail: "Too many conversion requests. Please try again later."
        ).ExecuteAsync(context.HttpContext);
    };
});

builder.Services.AddOptions<RateLimiterOptions>()
    .Configure<AuthOptions>((options, authOptions) =>
    {
        var perPrincipalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        {
            bool isConversionRequest =
                HttpMethods.IsPost(httpContext.Request.Method) &&
                (httpContext.Request.Path.Value?.EndsWith(
                     "/docx-to-pdf",
                     StringComparison.OrdinalIgnoreCase) == true ||
                 httpContext.Request.Path.Value?.EndsWith(
                     "/pptx-to-pdf",
                     StringComparison.OrdinalIgnoreCase) == true);

            if (!isConversionRequest)
            {
                return RateLimitPartition.GetNoLimiter<string>("bypass");
            }

            if (httpContext.Items.TryGetValue("AuthMode", out object? authModeObj) &&
                authModeObj is string authMode)
            {
                if (string.Equals(authMode, AuthTelemetry.ModeFirebaseJwt, StringComparison.Ordinal) &&
                    httpContext.Items.TryGetValue("VerifiedFirebaseUid", out object? uidObj) &&
                    uidObj is string verifiedUid &&
                    !string.IsNullOrWhiteSpace(verifiedUid))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        $"uid:{verifiedUid}",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = authOptions.AuthenticatedPermitLimitPerMinute,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0,
                            AutoReplenishment = true
                        });
                }

                if (string.Equals(authMode, AuthTelemetry.ModeLegacyDeviceId, StringComparison.Ordinal) &&
                    httpContext.Items.TryGetValue("LegacyDeviceId", out object? deviceObj) &&
                    deviceObj is string legacyDeviceId &&
                    !string.IsNullOrWhiteSpace(legacyDeviceId))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        $"legacy-dev:{legacyDeviceId}",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = authOptions.LegacyDevicePermitLimitPerMinute,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0,
                            AutoReplenishment = true
                        });
                }
            }

            return RateLimitPartition.GetFixedWindowLimiter(
                "unauthenticated-fallback",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 1,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        });

        var legacyGlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        {
            bool isLegacyConversion =
                HttpMethods.IsPost(httpContext.Request.Method) &&
                (httpContext.Request.Path.Value?.EndsWith(
                     "/docx-to-pdf",
                     StringComparison.OrdinalIgnoreCase) == true ||
                 httpContext.Request.Path.Value?.EndsWith(
                     "/pptx-to-pdf",
                     StringComparison.OrdinalIgnoreCase) == true) &&
                httpContext.Items.TryGetValue("AuthMode", out object? authModeObj) &&
                string.Equals(authModeObj as string, AuthTelemetry.ModeLegacyDeviceId, StringComparison.Ordinal);

            if (!isLegacyConversion)
            {
                return RateLimitPartition.GetNoLimiter<string>("bypass-legacy-global");
            }

            return RateLimitPartition.GetFixedWindowLimiter(
                "legacy-global",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = authOptions.LegacyGlobalPermitLimitPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        });

        options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            perPrincipalLimiter,
            legacyGlobalLimiter);
    });

builder.Services.AddHttpClient<IConversionService, GotenbergConversionService>((sp, client) =>
{
    string? baseUrl = builder.Configuration["Gotenberg:BaseUrl"];

    if (string.IsNullOrWhiteSpace(baseUrl))
    {
        throw new InvalidOperationException(
            "Gotenberg:BaseUrl configuration is missing."
        );
    }

    var timeoutOptions = sp.GetRequiredService<ConversionTimeoutOptions>();

    client.BaseAddress = new Uri(gotenbergOptions.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(timeoutOptions.RequestDeadlineSeconds);
});

builder.Services.AddHttpClient<GotenbergHealthClient>(client =>
{
    client.BaseAddress = new Uri(gotenbergOptions.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(2.5);
});

builder.Services.AddCors();
builder.Services.AddOptions<Microsoft.AspNetCore.Cors.Infrastructure.CorsOptions>()
    .Configure<IConfiguration>((options, config) =>
    {
        string[] allowedOrigins = config
            .GetSection("Cors:AllowedOrigins")
            .Get<string[]>() ?? [];

        options.AddPolicy("FrontendCors", policy =>
        {
            if (allowedOrigins.Length > 0)
            {
                policy.WithOrigins(allowedOrigins)
                    .WithMethods("GET", "POST", "OPTIONS")
                    .WithHeaders("Content-Type", "X-Device-ID", "Authorization");
            }
        });
    });
builder.Services.AddSingleton<PresentationFileValidator>();
builder.Services.AddSingleton<DocumentFileValidator>();

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(30);
    options.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(10);
});

builder.Services.AddOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>()
    .Configure<UploadLimitsOptions>((options, limits) =>
    {
        options.Limits.MaxRequestBodySize = limits.MaxRequestBodySizeBytes;
    });

builder.Services.AddOptions<FormOptions>()
    .Configure<UploadLimitsOptions>((options, limits) =>
    {
        options.MultipartBodyLengthLimit = limits.MaxRequestBodySizeBytes;
    });

var conversionLimits = builder.Configuration
    .GetSection(ConversionLimitsOptions.SectionName)
    .Get<ConversionLimitsOptions>() ?? new ConversionLimitsOptions();

conversionLimits.Validate();

builder.Services.AddSingleton(conversionLimits);

builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<IConfiguration>()
        .GetSection(ConversionTimeoutOptions.SectionName)
        .Get<ConversionTimeoutOptions>() ?? new ConversionTimeoutOptions();

    options.Validate();
    return options;
});




var app = builder.Build();

// Validate upload limits and conversion timeout at startup using the final built configuration.
_ = app.Services.GetRequiredService<UploadLimitsOptions>();
_ = app.Services.GetRequiredService<ConversionTimeoutOptions>();

app.UseExceptionHandler(exceptionApp =>
{
    static bool IsPayloadTooLargeException(Exception? exception)
    {
        while (exception is not null)
        {
            if (exception is BadHttpRequestException badHttpRequest &&
                badHttpRequest.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return true;
            }

            if (exception is InvalidDataException invalidData &&
                invalidData.Message.StartsWith("Multipart body length limit ", StringComparison.OrdinalIgnoreCase) &&
                invalidData.Message.EndsWith(" exceeded.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            exception = exception.InnerException;
        }

        return false;
    }

    exceptionApp.Run(async context =>
    {
        var exceptionFeature =
            context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();

        var logger = context.RequestServices
            .GetRequiredService<ILogger<Program>>();

        var traceId = System.Diagnostics.Activity.Current?.TraceId.ToString()
                      ?? context.TraceIdentifier;

        if (IsPayloadTooLargeException(exceptionFeature?.Error))
        {
            logger.LogWarning(
                exceptionFeature?.Error,
                "Request payload exceeded configured upload limit. RequestId: {RequestId}, Path: {Path}",
                traceId,
                context.Request.Path
            );

            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;

            await Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload too large.",
                detail: "The request body exceeds the maximum allowed size.",
                extensions: new Dictionary<string, object?>
                {
                    ["traceId"] = traceId
                }
            ).ExecuteAsync(context);

            return;
        }

        if (exceptionFeature?.Error is Exception exception)
        {
            logger.LogError(
                exception,
                "Unhandled exception occurred. RequestId: {RequestId}, Path: {Path}",
                traceId,
                context.Request.Path
            );
        }

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;

        await Results.Problem(
            statusCode: StatusCodes.Status500InternalServerError,
            title: "An unexpected server error occurred.",
            detail: "The request could not be completed. Please try again later.",
            extensions: new Dictionary<string, object?>
            {
                ["traceId"] = traceId
            }
        ).ExecuteAsync(context);
    });
});

// Process Azure Container Apps Envoy forwarded headers early.
// ForwardLimit = 1 restricts extraction to the rightmost ACA-appended IP,
// ignoring client-supplied left-hand X-Forwarded-For entries.
// KnownIPNetworks/KnownProxies are cleared because cae-pdfforge-std (Consumption,
// vnet: null) routes through dynamic managed Envoy proxies and container port 8080
// is isolated behind ACA ingress.
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    ForwardLimit = 1
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseRouting();

app.UseCors("FrontendCors");

// Secondary pre-authentication IP flood guard for conversion endpoints.
app.Use(async (context, next) =>
{
    string? path = context.Request.Path.Value;
    bool isConversionRequest =
        HttpMethods.IsPost(context.Request.Method) &&
        (path?.EndsWith("/docx-to-pdf", StringComparison.OrdinalIgnoreCase) == true ||
         path?.EndsWith("/pptx-to-pdf", StringComparison.OrdinalIgnoreCase) == true);

    if (isConversionRequest)
    {
        var preAuthIpLimiter = context.RequestServices
            .GetRequiredService<PartitionedRateLimiter<HttpContext>>();
        using RateLimitLease lease = await preAuthIpLimiter.AcquireAsync(
            context,
            1,
            context.RequestAborted);

        if (!lease.IsAcquired)
        {
            if (lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
            {
                context.Response.Headers.RetryAfter =
                    Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            }

            await Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Rate limit exceeded.",
                detail: "Too many conversion requests. Please try again later."
            ).ExecuteAsync(context);
            return;
        }
    }

    await next();
});

app.UseAuthentication();
app.UseAuthorization();

// Enforce Firebase JWT authentication or bounded legacy X-Device-ID compatibility
// before rate limiting and controller model binding.
app.Use(async (context, next) =>
{
    string? path = context.Request.Path.Value;

    bool isConversionRequest =
        HttpMethods.IsPost(context.Request.Method) &&
        (path?.EndsWith(
             "/docx-to-pdf",
             StringComparison.OrdinalIgnoreCase) == true ||
         path?.EndsWith(
             "/pptx-to-pdf",
             StringComparison.OrdinalIgnoreCase) == true);

    if (isConversionRequest)
    {
        var telemetry = context.RequestServices.GetRequiredService<AuthTelemetry>();
        string requestPath = path ?? string.Empty;
        bool hasAuthorizationHeader = context.Request.Headers.ContainsKey("Authorization");

        if (hasAuthorizationHeader)
        {
            if (context.User?.Identity?.IsAuthenticated == true &&
                context.Items.TryGetValue("VerifiedFirebaseUid", out object? uidObj) &&
                uidObj is string verifiedUid &&
                !string.IsNullOrWhiteSpace(verifiedUid))
            {
                telemetry.RecordFirebaseJwt(requestPath);
            }
            else
            {
                telemetry.RecordRejected(requestPath, "invalid_or_malformed_bearer");
                await Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Unauthorized.",
                    detail: "A valid Firebase bearer token is required."
                ).ExecuteAsync(context);
                return;
            }
        }
        else
        {
            var currentAuthOptions = context.RequestServices.GetRequiredService<AuthOptions>();
            var timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();

            if (!currentAuthOptions.IsLegacyFallbackActive(timeProvider.GetUtcNow()))
            {
                telemetry.RecordRejected(requestPath, "missing_authorization_legacy_disabled");
                await Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Unauthorized.",
                    detail: "Authentication is required."
                ).ExecuteAsync(context);
                return;
            }

            string deviceId = context.Request.Headers["X-Device-ID"].ToString();
            if (!Guid.TryParseExact(deviceId, "D", out Guid parsedDeviceId))
            {
                telemetry.RecordRejected(requestPath, "invalid_or_missing_legacy_device_id");
                await Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Unauthorized.",
                    detail: "A valid X-Device-ID header is required during legacy compatibility."
                ).ExecuteAsync(context);
                return;
            }

            context.Items["AuthMode"] = AuthTelemetry.ModeLegacyDeviceId;
            context.Items["LegacyDeviceId"] = parsedDeviceId.ToString("D");
            telemetry.RecordLegacyDeviceId(requestPath);
        }
    }

    await next();
});

app.Use(async (context, next) =>
{
    string? path = context.Request.Path.Value;

    bool isConversionRequest =
        HttpMethods.IsPost(context.Request.Method) &&
        (path?.EndsWith(
             "/docx-to-pdf",
             StringComparison.OrdinalIgnoreCase) == true ||
         path?.EndsWith(
             "/pptx-to-pdf",
             StringComparison.OrdinalIgnoreCase) == true);

    if (!isConversionRequest)
    {
        await next();
        return;
    }

    var timeoutOptions = context.RequestServices
        .GetRequiredService<ConversionTimeoutOptions>();

    CancellationToken clientDisconnectedToken = context.RequestAborted;

    using var deadlineCts = new CancellationTokenSource(
        TimeSpan.FromSeconds(timeoutOptions.RequestDeadlineSeconds));

    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
        clientDisconnectedToken,
        deadlineCts.Token);

    context.Items["ClientDisconnectedToken"] = clientDisconnectedToken;
    context.Items["DeadlineOnlyToken"] = deadlineCts.Token;
    context.RequestAborted = linkedCts.Token;

    static async Task WriteDeadlineTimeoutResponseAsync(
        HttpContext context,
        double deadlineSeconds,
        CancellationToken clientDisconnectedToken)
    {
        context.RequestAborted = clientDisconnectedToken;

        string traceId = System.Diagnostics.Activity.Current?.TraceId.ToString()
                         ?? context.TraceIdentifier;

        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogWarning(
            "Conversion request exceeded application deadline of {DeadlineSeconds}s. RequestId: {RequestId}, Path: {Path}",
            deadlineSeconds,
            traceId,
            context.Request.Path);

        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;

            await Results.Problem(
                statusCode: StatusCodes.Status504GatewayTimeout,
                title: "Request timed out.",
                detail: "The conversion request exceeded the maximum allowed processing time.",
                extensions: new Dictionary<string, object?>
                {
                    ["traceId"] = traceId
                }
            ).ExecuteAsync(context);

            await context.Response.CompleteAsync();
        }
    }

    try
    {
        await next();

        if (deadlineCts.IsCancellationRequested &&
            !clientDisconnectedToken.IsCancellationRequested &&
            !context.Response.HasStarted)
        {
            await WriteDeadlineTimeoutResponseAsync(
                context,
                timeoutOptions.RequestDeadlineSeconds,
                clientDisconnectedToken);
        }
    }
    catch (OperationCanceledException) when (
        deadlineCts.IsCancellationRequested &&
        !clientDisconnectedToken.IsCancellationRequested)
    {
        await WriteDeadlineTimeoutResponseAsync(
            context,
            timeoutOptions.RequestDeadlineSeconds,
            clientDisconnectedToken);
    }
    catch (OperationCanceledException) when (clientDisconnectedToken.IsCancellationRequested)
    {
        context.RequestAborted = clientDisconnectedToken;

        string traceId = System.Diagnostics.Activity.Current?.TraceId.ToString()
                         ?? context.TraceIdentifier;

        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogInformation(
            "Conversion request was cancelled by the client. RequestId: {RequestId}, Path: {Path}",
            traceId,
            context.Request.Path);
    }
    finally
    {
        context.RequestAborted = clientDisconnectedToken;
    }
});

app.UseRateLimiter();

// Eagerly parse multipart form for conversion endpoints after rate/concurrency limiting
// so the linked application deadline token cancels slow uploads during body reading.
app.Use(async (context, next) =>
{
    string? path = context.Request.Path.Value;

    bool isConversionRequest =
        HttpMethods.IsPost(context.Request.Method) &&
        (path?.EndsWith(
             "/docx-to-pdf",
             StringComparison.OrdinalIgnoreCase) == true ||
         path?.EndsWith(
             "/pptx-to-pdf",
             StringComparison.OrdinalIgnoreCase) == true);

    if (isConversionRequest && context.Request.HasFormContentType)
    {
        string traceId = System.Diagnostics.Activity.Current?.TraceId.ToString()
                         ?? context.TraceIdentifier;

        CancellationToken linkedDeadlineToken = context.RequestAborted;
        CancellationToken clientToken =
            context.Items.TryGetValue("ClientDisconnectedToken", out object? clientTokenObj) &&
            clientTokenObj is CancellationToken ct
                ? ct
                : CancellationToken.None;
        CancellationToken deadlineOnlyToken =
            context.Items.TryGetValue("DeadlineOnlyToken", out object? deadlineObj) &&
            deadlineObj is CancellationToken dt
                ? dt
                : CancellationToken.None;

        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(clientToken);
        // Keep Kestrel's original RequestAborted token on ReadFormAsync so deadline expiration
        // does not trigger Kestrel's mid-read RST before HTTP 504 is flushed.
        context.RequestAborted = clientToken;
        Task<IFormCollection> readTask = context.Request.ReadFormAsync(readCts.Token);
        context.RequestServices.GetService<Action<Task>>()?.Invoke(readTask);

        try
        {
            await readTask.WaitAsync(linkedDeadlineToken);
            context.RequestAborted = linkedDeadlineToken;
        }
        catch (OperationCanceledException)
            when (deadlineOnlyToken.IsCancellationRequested && !clientToken.IsCancellationRequested)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogWarning(
                "Conversion request exceeded application deadline during multipart upload. RequestId: {RequestId}, Path: {Path}",
                traceId,
                context.Request.Path);

            try
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.Headers.Connection = "close";
                    context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                    await Results.Problem(
                        statusCode: StatusCodes.Status504GatewayTimeout,
                        title: "Request timed out.",
                        detail: "The conversion request exceeded the maximum allowed processing time.",
                        extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
                    ).ExecuteAsync(context);
                    await context.Response.CompleteAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                logger.LogDebug(
                    ex,
                    "Failed to complete HTTP 504 response after multipart deadline expiry. RequestId: {RequestId}",
                    traceId);
            }
            finally
            {
                // Allow the flushed 504 TCP segment to be delivered before cancelling readCts
                // triggers Kestrel's mid-body socket reset for the unconsumed request stream.
                await Task.Delay(25);
                readCts.Cancel();
                try
                {
                    await readTask;
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException)
                {
                    // Expected when aborting the in-flight multipart read after flushing 504.
                }
            }

            return;
        }
        catch (OperationCanceledException)
        {
            // Genuine client disconnect: ensure readTask is observed before propagating.
            try
            {
                await readTask;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException)
            {
            }

            throw;
        }
        catch (BadHttpRequestException badHttpRequest)
            when (badHttpRequest.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogWarning(
                badHttpRequest,
                "Request payload exceeded configured upload limit. RequestId: {RequestId}, Path: {Path}",
                traceId,
                context.Request.Path);

            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload too large.",
                detail: "The request body exceeds the maximum allowed size.",
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
            ).ExecuteAsync(context);
            return;
        }
        catch (InvalidDataException invalidData)
            when (invalidData.Message.StartsWith("Multipart body length limit ", StringComparison.OrdinalIgnoreCase) &&
                  invalidData.Message.EndsWith(" exceeded.", StringComparison.OrdinalIgnoreCase))
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogWarning(
                invalidData,
                "Multipart request body exceeded configured upload limit. RequestId: {RequestId}, Path: {Path}",
                traceId,
                context.Request.Path);

            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload too large.",
                detail: "The request body exceeds the maximum allowed size.",
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
            ).ExecuteAsync(context);
            return;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogWarning(
                ex,
                "Malformed multipart request rejected. RequestId: {RequestId}, Path: {Path}",
                traceId,
                context.Request.Path);

            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid multipart request.",
                detail: "The request body could not be parsed as a valid multipart form.",
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
            ).ExecuteAsync(context);
            return;
        }
    }

    await next();
});

app.MapControllers();

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

app.MapGet("/ready", async (
    GotenbergHealthClient healthClient,
    CancellationToken cancellationToken) =>
{
    bool isHealthy = await healthClient.IsHealthyAsync(cancellationToken);

    if (!isHealthy)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Service unavailable.",
            detail: "Conversion engine is not ready.");
    }

    return Results.Ok(new { status = "ready" });
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Run();

public partial class Program { }

// There are two important keywords here.
// partial
// It tells the compiler that this declaration is another part of the same class, rather than a completely new class.
// The compiler combines your explicit declaration with the compiler-generated Program class.
// public
// The generated top-level Program class is normally internal.
// But our test project is a separate assembly:
// PdfStudioApi.Tests.dll
// It needs to access the API's Program type to initialize:
// WebApplicationFactory<Program>
// Making the class public allows that access.
