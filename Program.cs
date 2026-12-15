using PdfStudioApi.ConversionService;
using Microsoft.AspNetCore.Http.Features;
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

builder.Services.AddHttpClient<IConversionService, GotenbergConversionService>(client =>
{
    string? baseUrl = builder.Configuration["Gotenberg:BaseUrl"];

    if (string.IsNullOrWhiteSpace(baseUrl))
    {
        throw new InvalidOperationException(
            "Gotenberg:BaseUrl configuration is missing."
        );
    }

    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddSingleton<PresentationFileValidator>();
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

app.MapControllers();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
app.UseHttpsRedirection();
app.Run();
