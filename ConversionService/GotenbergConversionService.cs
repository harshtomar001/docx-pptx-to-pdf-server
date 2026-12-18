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
    private readonly ConversionLimitsOptions _conversionLimits;

    private const string GotenbergEndpoint =
        "/forms/libreoffice/convert";

    private const string PdfContentType =
        "application/pdf";

    public GotenbergConversionService(
        HttpClient httpClient,
        ILogger<GotenbergConversionService> logger,
        StoragePaths storagePaths,
        ConversionLimitsOptions conversionLimits)
    {
        _httpClient = httpClient;
        _logger = logger;
        _storagePaths = storagePaths;
        _conversionLimits = conversionLimits;
    }

    public Task<string> ConvertPptxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken)
    {
        return ConvertOfficeToPdfAsync(
            inputPath,
            OfficeDocumentType.Presentation,
            cancellationToken);
    }

    public Task<string> ConvertDocxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken)
    {
        return ConvertOfficeToPdfAsync(
            inputPath,
            OfficeDocumentType.Document,
            cancellationToken);
    }

    private async Task<string> ConvertOfficeToPdfAsync(
        string inputPath,
        OfficeDocumentType documentType,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException(
                "Input Office document was not found.",
                inputPath);
        }

        string extension =
            Path.GetExtension(inputPath).ToLowerInvariant();

        string contentType = GetContentType(
            extension,
            documentType);

        long inputSizeBytes = new FileInfo(inputPath).Length;

        string requestId =
            Activity.Current?.TraceId.ToString() ?? "unavailable";

        string fileName =
            Path.GetFileNameWithoutExtension(inputPath);

        string outputPdfPath = Path.Combine(
            _storagePaths.ConvertedDirectory,
            fileName + ".pdf");

        var stopwatch = Stopwatch.StartNew();

        _logger.LogInformation(
            "Gotenberg conversion started. RequestId: {RequestId}, " +
            "DocumentType: {DocumentType}, FileSizeBytes: {FileSizeBytes}, " +
            "Extension: {Extension}",
            requestId,
            documentType,
            inputSizeBytes,
            extension);

        try
        {
            using var inputStream = new FileStream(
                inputPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous);

            using var fileContent = new StreamContent(inputStream);

            fileContent.Headers.ContentType =
                new MediaTypeHeaderValue(contentType);

            using var multipartContent =
                new MultipartFormDataContent();

            multipartContent.Add(
                fileContent,
                "files",
                Path.GetFileName(inputPath));

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                GotenbergEndpoint)
            {
                Content = multipartContent
            };

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            _logger.LogInformation(
                "Gotenberg response received. RequestId: {RequestId}, " +
                "HttpStatusCode: {HttpStatusCode}",
                requestId,
                (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Gotenberg returned an unsuccessful response. " +
                    "RequestId: {RequestId}, HttpStatusCode: {HttpStatusCode}",
                    requestId,
                    (int)response.StatusCode);

                throw new HttpRequestException(
                    $"Gotenberg conversion failed. HTTP Status: " +
                    $"{(int)response.StatusCode}.",
                    null,
                    response.StatusCode);
            }

            string? responseContentType =
                response.Content.Headers.ContentType?.MediaType;

            if (!string.Equals(
                    responseContentType,
                    PdfContentType,
                    StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Gotenberg returned an unexpected content type. " +
                    "RequestId: {RequestId}, ContentType: {ContentType}",
                    requestId,
                    responseContentType);

                throw new InvalidOperationException(
                    "Gotenberg returned an unexpected response format.");
            }

            await using var responseStream =
                await response.Content.ReadAsStreamAsync(
                    cancellationToken);

            await using (var outputStream = new FileStream(
                outputPdfPath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None,
                81920,
                FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[81920];

                long totalBytesWritten = 0;

                while (true)
                {
                    int bytesRead = await responseStream.ReadAsync(
                        buffer.AsMemory(0, buffer.Length),
                        cancellationToken);

                    if (bytesRead == 0)
                    {
                        break;
                    }

                    if (totalBytesWritten + bytesRead >
                        _conversionLimits.MaxGeneratedPdfSizeBytes)
                    {
                        throw new InvalidOperationException(
                            "Generated PDF exceeded the maximum allowed " +
                            $"size of {_conversionLimits.MaxGeneratedPdfSizeBytes} bytes.");
                    }

                    await outputStream.WriteAsync(
                        buffer.AsMemory(0, bytesRead),
                        cancellationToken);

                    totalBytesWritten += bytesRead;
                }

                await outputStream.FlushAsync(cancellationToken);

                if (outputStream.Length < 5)
                {
                    throw new InvalidOperationException(
                        "Gotenberg returned an invalid PDF file.");
                }

                outputStream.Position = 0;

                byte[] signature = new byte[5];

                await outputStream.ReadExactlyAsync(
                    signature,
                    cancellationToken);

                string header =
                    Encoding.ASCII.GetString(signature);

                if (header != "%PDF-")
                {
                    throw new InvalidOperationException(
                        "The generated file does not have a valid PDF signature.");
                }
            }

            stopwatch.Stop();

            long outputSizeBytes =
                new FileInfo(outputPdfPath).Length;

            _logger.LogInformation(
                "Gotenberg conversion completed successfully. " +
                "RequestId: {RequestId}, DocumentType: {DocumentType}, " +
                "DurationMs: {DurationMs}, InputSizeBytes: {InputSizeBytes}, " +
                "OutputSizeBytes: {OutputSizeBytes}",
                requestId,
                documentType,
                stopwatch.ElapsedMilliseconds,
                inputSizeBytes,
                outputSizeBytes);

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
                    "Failed to clean up partial PDF output. " +
                    "RequestId: {RequestId}",
                    requestId);
            }

            throw;
        }
    }

    private static string GetContentType(
        string extension,
        OfficeDocumentType documentType)
    {
        return documentType switch
        {
            OfficeDocumentType.Presentation => extension switch
            {
                ".pptx" =>
                    "application/vnd.openxmlformats-officedocument.presentationml.presentation",

                ".ppt" =>
                    "application/vnd.ms-powerpoint",

                _ => throw new NotSupportedException(
                    "Only PPT and PPTX files are supported.")
            },

            OfficeDocumentType.Document => extension switch
            {
                ".docx" =>
                    "application/vnd.openxmlformats-officedocument.wordprocessingml.document",

                ".doc" =>
                    "application/msword",

                _ => throw new NotSupportedException(
                    "Only DOC and DOCX files are supported.")
            },

            _ => throw new NotSupportedException(
                "Unsupported Office document type.")
        };
    }

    private enum OfficeDocumentType
    {
        Presentation,
        Document
    }
}
