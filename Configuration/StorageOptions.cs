namespace PdfStudioApi.Configuration;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public string UploadDirectory { get; set; } = "uploadPPT";

    public string ConvertedDirectory { get; set; } = "convertedPDF";

    public string DocumentUploadDirectory { get; set; } = "uploadDOC";

    public bool CleanupEnabled { get; set; } = true;

    public int CleanupIntervalMinutes { get; set; } = 15;

    public int MinimumFileAgeHours { get; set; } = 2;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(UploadDirectory))
        {
            throw new InvalidOperationException(
                "Storage:UploadDirectory cannot be empty."
            );
        }

        if (string.IsNullOrWhiteSpace(ConvertedDirectory))
        {
            throw new InvalidOperationException(
                "Storage:ConvertedDirectory cannot be empty."
            );
        }

        if (string.IsNullOrWhiteSpace(DocumentUploadDirectory))
        {
            throw new InvalidOperationException(
                "Storage:DocumentUploadDirectory cannot be empty."
            );
        }
        if (CleanupIntervalMinutes <= 0)
            throw new InvalidOperationException(
                "Storage:CleanupIntervalMinutes must be greater than zero.");

        if (MinimumFileAgeHours <= 0)
            throw new InvalidOperationException(
                "Storage:MinimumFileAgeHours must be greater than zero.");

    }
}