namespace PdfStudioApi.ConversionService;

public interface IConversionService
{
    Task<string> ConvertPptxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken);

    Task<string> ConvertDocxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken);
}
