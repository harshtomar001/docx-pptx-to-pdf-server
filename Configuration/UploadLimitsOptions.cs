namespace PdfStudioApi.Configuration;

public sealed class UploadLimitsOptions
{
    public const string SectionName = "UploadLimits";

    public const long DefaultMaxFileSizeBytes = 136_314_880L; // 130 MiB
    public const long DefaultMaxRequestBodySizeBytes = 138_412_032L; // 132 MiB

    public long MaxFileSizeBytes { get; set; } = DefaultMaxFileSizeBytes;

    public long MaxRequestBodySizeBytes { get; set; } = DefaultMaxRequestBodySizeBytes;

    public void Validate()
    {
        if (MaxFileSizeBytes <= 0)
        {
            throw new InvalidOperationException(
                "UploadLimits:MaxFileSizeBytes must be greater than zero."
            );
        }

        if (MaxRequestBodySizeBytes <= 0)
        {
            throw new InvalidOperationException(
                "UploadLimits:MaxRequestBodySizeBytes must be greater than zero."
            );
        }

        if (MaxFileSizeBytes > MaxRequestBodySizeBytes)
        {
            throw new InvalidOperationException(
                "UploadLimits:MaxFileSizeBytes must not exceed UploadLimits:MaxRequestBodySizeBytes."
            );
        }
    }

}