using Microsoft.Extensions.Logging.Abstractions;
using PdfStudioApi.Configuration;
using PdfStudioApi.Storage;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class TemporaryFileCleanupServiceTests
{
    [Theory]
    [InlineData(false, ".ppt")]
    [InlineData(false, ".pptx")]
    [InlineData(true, ".pdf")]
    public async Task Cleanup_StaleRecognizedFile_DeletesFile(
        bool convertedFile,
        string extension)
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = CreateStorageOptions();

            var paths = new StoragePaths(options, root);
            paths.EnsureDirectoriesExist();

            string directory = convertedFile
                ? paths.ConvertedDirectory
                : paths.UploadDirectory;

            string filePath = Path.Combine(
                directory,
                Guid.NewGuid().ToString("D") + extension);

            await File.WriteAllTextAsync(filePath, "temporary content");

            File.SetLastWriteTimeUtc(
                filePath,
                DateTime.UtcNow.AddHours(-3));

            var service = new TemporaryFileCleanupService(
                options,
                paths,
                new ActiveFileRegistry(),
                NullLogger<TemporaryFileCleanupService>.Instance);

            await service.StartAsync(CancellationToken.None);

			try
			{
    			DateTime deadline = DateTime.UtcNow.AddSeconds(5);

    			while (File.Exists(filePath) && DateTime.UtcNow < deadline)
    			{
        			await Task.Delay(25);
    			}
			}
			finally
			{
    				await service.StopAsync(CancellationToken.None);
			}

			Assert.False(
    			File.Exists(filePath),
    			$"Expected stale temporary file to be deleted: {filePath}");
        	}
        	finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Cleanup_ActiveFile_PreservesFile()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = CreateStorageOptions();
            var paths = new StoragePaths(options, root);
            paths.EnsureDirectoriesExist();

            string activeFile = Path.Combine(
                paths.UploadDirectory,
                Guid.NewGuid().ToString("D") + ".pptx");

            string sentinelFile = Path.Combine(
                paths.UploadDirectory,
                Guid.NewGuid().ToString("D") + ".pptx");

            await File.WriteAllTextAsync(activeFile, "active content");
            await File.WriteAllTextAsync(sentinelFile, "sentinel content");

            File.SetLastWriteTimeUtc(
                activeFile,
                DateTime.UtcNow.AddHours(-3));

            File.SetLastWriteTimeUtc(
                sentinelFile,
                DateTime.UtcNow.AddHours(-3));

            var registry = new ActiveFileRegistry();

            using var ownership = registry.RegisterActiveFile(activeFile);

            var service = new TemporaryFileCleanupService(
                options,
                paths,
                registry,
                NullLogger<TemporaryFileCleanupService>.Instance);

            await service.StartAsync(CancellationToken.None);

            try
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);

                while (File.Exists(sentinelFile) &&
                       DateTime.UtcNow < deadline)
                {
                    await Task.Delay(25);
                }
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }

            Assert.False(
                File.Exists(sentinelFile),
                "The stale sentinel file should have been deleted.");

            Assert.True(
                File.Exists(activeFile),
                "The active file must not be deleted.");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Cleanup_RecentlyModifiedFile_PreservesFile()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = CreateStorageOptions();
            var paths = new StoragePaths(options, root);
            paths.EnsureDirectoriesExist();

            string recentFile = Path.Combine(
                paths.UploadDirectory,
                Guid.NewGuid().ToString("D") + ".pptx");

            string sentinelFile = Path.Combine(
                paths.UploadDirectory,
                Guid.NewGuid().ToString("D") + ".pptx");

            await File.WriteAllTextAsync(recentFile, "recent content");
            await File.WriteAllTextAsync(sentinelFile, "sentinel content");

            File.SetLastWriteTimeUtc(
                recentFile,
                DateTime.UtcNow.AddMinutes(-30));

            File.SetLastWriteTimeUtc(
                sentinelFile,
                DateTime.UtcNow.AddHours(-3));

            var service = new TemporaryFileCleanupService(
                options,
                paths,
                new ActiveFileRegistry(),
                NullLogger<TemporaryFileCleanupService>.Instance);

            await service.StartAsync(CancellationToken.None);

            try
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);

                while (File.Exists(sentinelFile) &&
                       DateTime.UtcNow < deadline)
                {
                    await Task.Delay(25);
                }
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }

            Assert.False(
                File.Exists(sentinelFile),
                "The stale sentinel file should have been deleted.");

            Assert.True(
                File.Exists(recentFile),
                "A recently modified file must be preserved.");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Cleanup_UnknownFiles_PreservesFiles()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = CreateStorageOptions();
            var paths = new StoragePaths(options, root);
            paths.EnsureDirectoriesExist();

            string unknownName = Path.Combine(
                paths.UploadDirectory,
                "important-presentation.pptx");

            string unsupportedExtension = Path.Combine(
                paths.UploadDirectory,
                Guid.NewGuid().ToString("D") + ".docx");

            string sentinelFile = Path.Combine(
                paths.UploadDirectory,
                Guid.NewGuid().ToString("D") + ".pptx");

            await File.WriteAllTextAsync(unknownName, "important content");
            await File.WriteAllTextAsync(unsupportedExtension, "document content");
            await File.WriteAllTextAsync(sentinelFile, "sentinel content");

            foreach (string path in new[]
            {
                unknownName,
                unsupportedExtension,
                sentinelFile
            })
            {
                File.SetLastWriteTimeUtc(
                    path,
                    DateTime.UtcNow.AddHours(-3));
            }

            var service = new TemporaryFileCleanupService(
                options,
                paths,
                new ActiveFileRegistry(),
                NullLogger<TemporaryFileCleanupService>.Instance);

            await service.StartAsync(CancellationToken.None);

            try
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);

                while (File.Exists(sentinelFile) &&
                       DateTime.UtcNow < deadline)
                {
                    await Task.Delay(25);
                }
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }

            Assert.False(File.Exists(sentinelFile),
                "The recognized stale sentinel should be deleted.");

            Assert.True(File.Exists(unknownName),
                "A file without a GUID filename must be preserved.");

            Assert.True(File.Exists(unsupportedExtension),
                "An unsupported file extension must be preserved.");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData(".doc")]
    [InlineData(".docx")]
    public async Task Cleanup_StaleDocumentUpload_DeletesFile(
        string extension)
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = CreateStorageOptions();

            var paths = new StoragePaths(options, root);
            paths.EnsureDirectoriesExist();

            string filePath = Path.Combine(
                paths.DocumentUploadDirectory,
                Guid.NewGuid().ToString("D") + extension);

            await File.WriteAllTextAsync(
                filePath, "temporary document");

            File.SetLastWriteTimeUtc(
                filePath,
                DateTime.UtcNow.AddHours(-3));

            var service = new TemporaryFileCleanupService(
                options,
                paths,
                new ActiveFileRegistry(),
                NullLogger<TemporaryFileCleanupService>.Instance);

            await service.StartAsync(CancellationToken.None);

            try
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);

                while (File.Exists(filePath) &&
                       DateTime.UtcNow < deadline)
                {
                    await Task.Delay(25);
                }
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }

            Assert.False(
                File.Exists(filePath),
                $"Stale document upload was not deleted: {filePath}");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task Cleanup_Disabled_PreservesStaleFile()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = CreateStorageOptions();
            options.CleanupEnabled = false;

            var paths = new StoragePaths(options, root);
            paths.EnsureDirectoriesExist();

            string staleFile = Path.Combine(
                paths.UploadDirectory,
                Guid.NewGuid().ToString("D") + ".pptx");

            await File.WriteAllTextAsync(staleFile, "temporary content");

            File.SetLastWriteTimeUtc(
                staleFile,
                DateTime.UtcNow.AddHours(-3));

            var service = new TemporaryFileCleanupService(
                options,
                paths,
                new ActiveFileRegistry(),
                NullLogger<TemporaryFileCleanupService>.Instance);

            await service.StartAsync(CancellationToken.None);
            await service.StopAsync(CancellationToken.None);

            Assert.True(
                File.Exists(staleFile),
                "Cleanup-disabled mode must preserve stale files.");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static StorageOptions CreateStorageOptions()
    {
        return new StorageOptions
        {
            UploadDirectory = "uploads",
            ConvertedDirectory = "converted",
            DocumentUploadDirectory = "documents",
            CleanupEnabled = true,
            CleanupIntervalMinutes = 60,
            MinimumFileAgeHours = 2
        };
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "PdfStudioCleanupTests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(path);

        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}