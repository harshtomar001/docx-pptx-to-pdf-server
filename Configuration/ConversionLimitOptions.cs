namespace PdfStudioApi.Configuration;

public sealed class ConversionLimitsOptions
{
    public const string SectionName = "ConversionLimits";

    public const long DefaultMaxGeneratedPdfSizeBytes =
        100L * 1024 * 1024;

    public long MaxGeneratedPdfSizeBytes { get; set; } =
        DefaultMaxGeneratedPdfSizeBytes;

    public void Validate()
    {
        if (MaxGeneratedPdfSizeBytes <= 0)
        {
            throw new InvalidOperationException(
                "ConversionLimits:MaxGeneratedPdfSizeBytes must be greater than zero.");
        }
    }
}