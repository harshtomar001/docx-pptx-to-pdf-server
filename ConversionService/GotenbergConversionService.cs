using System.Net.Http.Headers;
using System.Text;

namespace PdfStudioApi.ConversionService;

public class GotenbergConversionService:IConversionService
{
    private readonly HttpClient _httpClient;
    
    public GotenbergConversionService(HttpClient httpClient)
{
    _httpClient = httpClient;
}

public async Task<string> ConvertPptxToPdfAsync(string inputPath)
{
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

    string outputFolder = Path.GetFullPath("convertedPDF");

    Directory.CreateDirectory(outputFolder);

    string fileName = Path.GetFileNameWithoutExtension(inputPath);

    string outputPdfPath = Path.Combine(
        outputFolder,
        fileName + ".pdf"
    );

    try
    {
        using var inputStream = new FileStream(
            inputPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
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

        using var response = await _httpClient.PostAsync(
            "/forms/libreoffice/convert",
            multipartContent
        );

        if (!response.IsSuccessStatusCode)
        {
            string errorResponse =
                await response.Content.ReadAsStringAsync();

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
            throw new InvalidOperationException(
                "Gotenberg returned an unexpected response format."
            );
        }

        await using (var outputStream = new FileStream(
            outputPdfPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None))
        {
            await response.Content.CopyToAsync(outputStream);

            await outputStream.FlushAsync();

            if (outputStream.Length < 5)
            {
                throw new InvalidOperationException(
                    "Gotenberg returned an invalid PDF file."
                );
            }

            outputStream.Position = 0;

            byte[] signature = new byte[5];

            await outputStream.ReadExactlyAsync(signature);
            
            string header = Encoding.ASCII.GetString(signature);

            if (header != "%PDF-")
            {
                throw new InvalidOperationException(
                    "The generated file does not have a valid PDF signature."
                );
            }
        }

        return outputPdfPath;
    }
    catch
    {
        if (File.Exists(outputPdfPath))
        {
            File.Delete(outputPdfPath);
        }

        throw;
    }
}

    
    
    
}

