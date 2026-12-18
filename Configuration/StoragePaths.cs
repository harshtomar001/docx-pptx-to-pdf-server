namespace PdfStudioApi.Configuration;

public sealed class StoragePaths
{
    public string UploadDirectory { get; }

    public string ConvertedDirectory { get; }

    public string DocumentUploadDirectory { get; }

    public StoragePaths(StorageOptions options, string contentRootPath)
    {
        ArgumentNullException.ThrowIfNull(options);

        UploadDirectory = ResolvePath(
            options.UploadDirectory,
            contentRootPath
        );

        ConvertedDirectory = ResolvePath(
            options.ConvertedDirectory,
            contentRootPath
        );

        DocumentUploadDirectory = ResolvePath(
            options.DocumentUploadDirectory,
            contentRootPath
        );

        ValidateDirectoryPaths();
    }

    private static string ResolvePath(
        string configuredPath,
        string contentRootPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            throw new InvalidOperationException(
                "Storage directory paths cannot be empty.");
        }

        return Path.GetFullPath(
            configuredPath,
            contentRootPath
        );
    }

    private void ValidateDirectoryPaths()
    {
        var directories = new[]
        {
            UploadDirectory,
            ConvertedDirectory,
            DocumentUploadDirectory
        };

        for (int i = 0; i < directories.Length; i++)
        {
            for (int j = i + 1; j < directories.Length; j++)
            {
                if (PathsOverlap(directories[i], directories[j]))
                {
                    throw new InvalidOperationException(
                        "Storage directories must be distinct and must not overlap. " +
                        $"Conflicting paths: '{directories[i]}' and '{directories[j]}'.");
                }
            }
        }
    }

    private static bool PathsOverlap(string first, string second)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string firstWithSeparator =
            Path.EndsInDirectorySeparator(first)
                ? first
                : first + Path.DirectorySeparatorChar;

        string secondWithSeparator =
            Path.EndsInDirectorySeparator(second)
                ? second
                : second + Path.DirectorySeparatorChar;

        return string.Equals(first, second, comparison)
            || first.StartsWith(secondWithSeparator, comparison)
            || second.StartsWith(firstWithSeparator, comparison);
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(UploadDirectory);
        Directory.CreateDirectory(ConvertedDirectory);
        Directory.CreateDirectory(DocumentUploadDirectory);
    }
}