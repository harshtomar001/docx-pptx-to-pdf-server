using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using PdfStudioApi.ConversionService;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using PdfStudioApi.Validation;
using PdfStudioApi.Configuration;
using PdfStudioApi.Storage;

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

    options.GlobalLimiter =
        PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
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

            string deviceId =
                httpContext.Request.Headers["X-Device-ID"].ToString();

            string partitionKey =
                Guid.TryParseExact(deviceId, "D", out Guid parsedId)
                    ? parsedId.ToString("D")
                    : "invalid-device-id";

            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 5,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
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

builder.Services.AddOptions<ForwardedHeadersOptions>()
    .Configure<IConfiguration>((options, config) =>
    {
        options.ForwardedHeaders =
            ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;

        var configuredProxies = config
            .GetSection("ForwardedHeaders:KnownProxies")
            .Get<string[]>() ?? [];

        foreach (string proxy in configuredProxies)
        {
            if (IPAddress.TryParse(proxy, out IPAddress? ip))
            {
                options.KnownProxies.Add(ip);
            }
        }

        var configuredNetworks = config
            .GetSection("ForwardedHeaders:KnownNetworks")
            .Get<string[]>() ?? [];

        foreach (string cidr in configuredNetworks)
        {
            if (System.Net.IPNetwork.TryParse(cidr, out System.Net.IPNetwork network))
            {
                options.KnownIPNetworks.Add(network);
            }
        }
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
                    .WithHeaders("Content-Type", "X-Device-ID");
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

app.UseForwardedHeaders();

app.UseHttpsRedirection();

app.UseRouting();

app.UseCors("FrontendCors");

// Validate device ID before rate limiting and controller model binding.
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
        string deviceId =
            context.Request.Headers["X-Device-ID"].ToString();

        if (!Guid.TryParseExact(deviceId, "D", out _))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid device ID.",
                detail: "A valid X-Device-ID header is required."
            ).ExecuteAsync(context);

            return;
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
