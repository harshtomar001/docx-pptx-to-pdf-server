using System.Threading.RateLimiting;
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
builder.Services.AddControllers();
builder.Services.AddProblemDetails();

var uploadLimits = builder.Configuration
    .GetSection(UploadLimitsOptions.SectionName)
    .Get<UploadLimitsOptions>() ?? new UploadLimitsOptions();

uploadLimits.Validate();

builder.Services.AddSingleton(uploadLimits);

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

    options.AddConcurrencyLimiter("conversion", limiterOptions =>
    {
        limiterOptions.PermitLimit = concurrencyOptions.PermitLimit;
        limiterOptions.QueueLimit = concurrencyOptions.QueueLimit;
        limiterOptions.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
});


builder.Services.AddHttpClient<IConversionService, GotenbergConversionService>(client =>
{
    string? baseUrl = builder.Configuration["Gotenberg:BaseUrl"];

    if (string.IsNullOrWhiteSpace(baseUrl))
    {
        throw new InvalidOperationException(
            "Gotenberg:BaseUrl configuration is missing."
        );
    }

    client.BaseAddress = new Uri(gotenbergOptions.BaseUrl);
    client.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddSingleton<PresentationFileValidator>();
builder.Services.AddSingleton<DocumentFileValidator>();

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize =
        uploadLimits.MaxRequestBodySizeBytes;

    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(30);
    options.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(10);
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit =
        uploadLimits.MaxRequestBodySizeBytes;
});

var conversionLimits = builder.Configuration
    .GetSection(ConversionLimitsOptions.SectionName)
    .Get<ConversionLimitsOptions>() ?? new ConversionLimitsOptions();

conversionLimits.Validate();

builder.Services.AddSingleton(conversionLimits);




var app = builder.Build();

app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var exceptionFeature =
            context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();

        var logger = context.RequestServices
            .GetRequiredService<ILogger<Program>>();

        var traceId = System.Diagnostics.Activity.Current?.TraceId.ToString()
                      ?? context.TraceIdentifier;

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

app.UseHttpsRedirection();
app.UseRouting();
app.UseRateLimiter();

app.MapControllers();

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
