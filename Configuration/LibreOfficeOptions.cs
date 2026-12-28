namespace PdfStudioApi.Configuration;

public sealed class LibreOfficeOptions
{
    public const string SectionName = "LibreOffice";
    public const int DefaultTimeoutSeconds = 180;

    public string? ExecutablePath { get; set; }

    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    public string? ProfileRootDirectory { get; set; }

    public void Validate()
    {
        if (TimeoutSeconds <= 0)
        {
            throw new InvalidOperationException(
                "LibreOffice:TimeoutSeconds must be greater than zero.");
        }
    }

    public string ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(ExecutablePath))
        {
            return ExecutablePath.Trim();
        }

        if (OperatingSystem.IsWindows())
        {
            string windowsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "LibreOffice",
                "program",
                "soffice.com");

            if (File.Exists(windowsPath))
            {
                return windowsPath;
            }

            return "soffice.com";
        }

        return "soffice";
    }

    public string ResolveProfileRootDirectory()
    {
        if (!string.IsNullOrWhiteSpace(ProfileRootDirectory))
        {
            return Path.GetFullPath(ProfileRootDirectory);
        }

        return Path.Combine(Path.GetTempPath(), "PdfStudioLibreOffice");
    }
}
