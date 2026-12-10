namespace PdfStudioApi.Configuration;

public sealed class UploadLimitsOptions
{
    public const string SectionName = "UploadLimits";

    public const long DefaultMaxRequestBodySizeBytes = 600L * 1024 * 1024;

    public long MaxRequestBodySizeBytes { get; set; } = DefaultMaxRequestBodySizeBytes;

    public void Validate()
    {
        if (MaxRequestBodySizeBytes <= 0)
        {
            throw new InvalidOperationException(
                "UploadLimits:MaxRequestBodySizeBytes must be greater than zero."
            );
        }
    }

}