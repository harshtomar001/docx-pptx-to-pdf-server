namespace PdfStudioApi.Configuration;

public sealed class StoragePaths
{
    public string UploadDirectory { get; }

    public string ConvertedDirectory { get; }

    public string DocumentUploadDirectory { get; }

    public StoragePaths(StorageOptions options, string contentRootPath)
    {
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
    }

    private static string ResolvePath(
        string configuredPath,
        string contentRootPath)
    {
        return Path.GetFullPath(
            configuredPath,
            contentRootPath
        );
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(UploadDirectory);
        Directory.CreateDirectory(ConvertedDirectory);
        Directory.CreateDirectory(DocumentUploadDirectory);
    }
}