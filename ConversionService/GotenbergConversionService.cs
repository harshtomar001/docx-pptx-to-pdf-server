using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using PdfStudioApi.Configuration;

namespace PdfStudioApi.ConversionService;

public class GotenbergConversionService : IConversionService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<GotenbergConversionService> _logger;
    private readonly StoragePaths _storagePaths;

    public GotenbergConversionService(
        HttpClient httpClient,
        ILogger<GotenbergConversionService> logger,
        StoragePaths storagePaths)
    {
        _httpClient = httpClient;
        _logger = logger;
        _storagePaths = storagePaths;
    }

    public async Task<string> ConvertPptxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException(
                "Input presentation file was not found.",
                inputPath
            );
        }

        string extension = Path.GetExtension(inputPath).ToLowerInvariant();

        string contentType = extension switch
        {
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".ppt" => "application/vnd.ms-powerpoint",
            _ => throw new NotSupportedException(
                "Only PPT and PPTX files are supported."
            )
        };

        long inputSizeBytes = new FileInfo(inputPath).Length;
        string requestId = Activity.Current?.TraceId.ToString() ?? "unavailable";

        string fileName = Path.GetFileNameWithoutExtension(inputPath);

        string outputPdfPath = Path.Combine(
            _storagePaths.ConvertedDirectory,
            fileName + ".pdf"
        );

        var stopwatch = Stopwatch.StartNew();

        _logger.LogInformation(
            "Gotenberg conversion started. RequestId: {RequestId}, FileSizeBytes: {FileSizeBytes}, Extension: {Extension}",
            requestId,
            inputSizeBytes,
            extension
        );

        try
        {
            using var inputStream = new FileStream(
                inputPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous
            );

            using var fileContent = new StreamContent(inputStream);

            fileContent.Headers.ContentType =
                new MediaTypeHeaderValue(contentType);

            using var multipartContent = new MultipartFormDataContent();

            multipartContent.Add(
                fileContent,
                "files",
                Path.GetFileName(inputPath)
            );

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                "/forms/libreoffice/convert"
            )
            {
                Content = multipartContent
            };

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken
            );

            _logger.LogInformation(
                "Gotenberg response received. RequestId: {RequestId}, HttpStatusCode: {HttpStatusCode}",
                requestId,
                (int)response.StatusCode
            );

            if (!response.IsSuccessStatusCode)
            {
                string errorResponse =
                    await response.Content.ReadAsStringAsync(cancellationToken);

                _logger.LogWarning(
                    "Gotenberg returned an unsuccessful response. RequestId: {RequestId}, HttpStatusCode: {HttpStatusCode}",
                    requestId,
                    (int)response.StatusCode
                );

                throw new HttpRequestException(
                    $"Gotenberg conversion failed. " +
                    $"HTTP Status: {(int)response.StatusCode}. " +
                    $"Details: {errorResponse}",
                    null,
                    response.StatusCode
                );
            }

            string? responseContentType =
                response.Content.Headers.ContentType?.MediaType;

            if (!string.Equals(
                    responseContentType,
                    "application/pdf",
                    StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Gotenberg returned an unexpected content type. RequestId: {RequestId}, ContentType: {ContentType}",
                    requestId,
                    responseContentType
                );

                throw new InvalidOperationException(
                    "Gotenberg returned an unexpected response format."
                );
            }

            await using var responseStream =
                await response.Content.ReadAsStreamAsync(cancellationToken);

            await using (var outputStream = new FileStream(
                             outputPdfPath,
                             FileMode.Create,
                             FileAccess.ReadWrite,
                             FileShare.None,
                             81920,
                             FileOptions.Asynchronous))
            {
                await responseStream.CopyToAsync(
                    outputStream,
                    81920,
                    cancellationToken
                );

                await outputStream.FlushAsync(cancellationToken);

                if (outputStream.Length < 5)
                {
                    throw new InvalidOperationException(
                        "Gotenberg returned an invalid PDF file."
                    );
                }

                outputStream.Position = 0;

                byte[] signature = new byte[5];

                await outputStream.ReadExactlyAsync(
                    signature,
                    cancellationToken
                );

                string header = Encoding.ASCII.GetString(signature);

                if (header != "%PDF-")
                {
                    throw new InvalidOperationException(
                        "The generated file does not have a valid PDF signature."
                    );
                }
            }

            stopwatch.Stop();

            long outputSizeBytes = new FileInfo(outputPdfPath).Length;

            _logger.LogInformation(
                "Gotenberg conversion completed successfully. RequestId: {RequestId}, DurationMs: {DurationMs}, InputSizeBytes: {InputSizeBytes}, OutputSizeBytes: {OutputSizeBytes}",
                requestId,
                stopwatch.ElapsedMilliseconds,
                inputSizeBytes,
                outputSizeBytes
            );

            return outputPdfPath;
        }
        catch
        {
            stopwatch.Stop();

            try
            {
                if (File.Exists(outputPdfPath))
                {
                    File.Delete(outputPdfPath);
                }
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(
                    cleanupException,
                    "Failed to clean up partial PDF output. RequestId: {RequestId}",
                    requestId
                );
            }

            throw;
        }
    }
}