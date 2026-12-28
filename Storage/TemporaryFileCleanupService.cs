namespace PdfStudioApi.Storage;

using System.Globalization;
using PdfStudioApi.Configuration;

public sealed class TemporaryFileCleanupService : BackgroundService
{
    private readonly StorageOptions _storageOptions;
    private readonly StoragePaths _storagePaths;
    private readonly ActiveFileRegistry _activeFileRegistry;
    private readonly LibreOfficeOptions? _libreOfficeOptions;
    private readonly ILogger<TemporaryFileCleanupService> _logger;

    public TemporaryFileCleanupService(
        StorageOptions storageOptions,
        StoragePaths storagePaths,
        ActiveFileRegistry activeFileRegistry,
        ILogger<TemporaryFileCleanupService> logger,
        LibreOfficeOptions? libreOfficeOptions = null)
    {
        _storageOptions = storageOptions;
        _storagePaths = storagePaths;
        _activeFileRegistry = activeFileRegistry;
        _libreOfficeOptions = libreOfficeOptions;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        if (!_storageOptions.CleanupEnabled)
        {
            _logger.LogInformation(
                "Temporary file cleanup is disabled.");

            return;
        }

        _logger.LogInformation(
            "Temporary file cleanup service started.");

        using var timer = new PeriodicTimer(
            TimeSpan.FromMinutes(
                _storageOptions.CleanupIntervalMinutes));

        // Run once when the service starts.
        await RunCleanupSafelyAsync(stoppingToken);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunCleanupSafelyAsync(stoppingToken);
        }
    }

    private Task RunCleanupSafelyAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            CleanupDirectory(
                _storagePaths.UploadDirectory,
                IsTemporaryPresentationUpload,
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to clean temporary presentation uploads.");
        }

        try
        {
            CleanupDirectory(
                _storagePaths.ConvertedDirectory,
                IsTemporaryConvertedPdf,
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to clean converted PDF files.");
        }

        try
        {
            CleanupDirectory(
                _storagePaths.DocumentUploadDirectory,
                IsTemporaryDocumentUpload,
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to clean temporary document uploads.");
        }

        if (_libreOfficeOptions is not null)
        {
            try
            {
                CleanupOrphanedLibreOfficeProfiles(
                    _libreOfficeOptions.ResolveProfileRootDirectory(),
                    cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Failed to clean orphaned LibreOffice profile directories.");
            }
        }

        return Task.CompletedTask;
    }

    private void CleanupOrphanedLibreOfficeProfiles(
        string profileRoot,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(profileRoot))
            return;

        var rootAttributes = File.GetAttributes(profileRoot);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            return;

        DateTime cutoff = DateTime.UtcNow.AddHours(-_storageOptions.MinimumFileAgeHours);

        foreach (string dir in Directory.EnumerateDirectories(profileRoot, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;

                string name = Path.GetFileName(dir);
                if (!Guid.TryParseExact(name, "N", out _))
                    continue;

                var info = new DirectoryInfo(dir);
                if (!info.Exists || info.LastWriteTimeUtc > cutoff)
                    continue;

                Directory.Delete(dir, recursive: true);

                _logger.LogInformation(
                    "Deleted orphaned LibreOffice profile directory: {Directory}",
                    dir);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Could not inspect or delete orphaned LibreOffice profile: {Directory}",
                    dir);
            }
        }
    }

    private void CleanupDirectory(
        string directory,
        Func<string, bool> isRecognizedFile,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory))
            return;

        // Never recursively traverse storage directories.
        var directoryAttributes = File.GetAttributes(directory);

        if ((directoryAttributes & FileAttributes.ReparsePoint) != 0)
        {
            _logger.LogWarning(
                "Skipping storage directory because it is a reparse point: {Directory}",
                directory);

            return;
        }

        foreach (var path in Directory.EnumerateFiles(
            directory,
            "*",
            SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                CleanupFile(path, directory, isRecognizedFile);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Could not inspect or delete temporary file: {Path}",
                    path);
            }
        }
    }

    private void CleanupFile(
        string path,
        string directory,
        Func<string, bool> isRecognizedFile)
    {
        string fullPath = Path.GetFullPath(path);
        string fullDirectory = Path.GetFullPath(directory);

        // Only direct children of the configured directory are eligible.
        if (!string.Equals(
            Path.GetDirectoryName(fullPath),
            fullDirectory,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal))
        {
            return;
        }

        var attributes = File.GetAttributes(fullPath);

        // Do not follow or delete symbolic links or other reparse points.
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return;

        if ((attributes & FileAttributes.Directory) != 0)
            return;

        string fileName = Path.GetFileName(fullPath);

        if (!isRecognizedFile(fileName))
            return;

        // The claim prevents a request from acquiring ownership while
        // this cleanup operation is inspecting or deleting the file.
        using var cleanupClaim =
            _activeFileRegistry.TryClaimForCleanup(fullPath);

        if (cleanupClaim is null)
            return;

        var fileInfo = new FileInfo(fullPath);

        if (!fileInfo.Exists)
            return;

        DateTime cutoff = DateTime.UtcNow.AddHours(
            -_storageOptions.MinimumFileAgeHours);

        if (fileInfo.LastWriteTimeUtc > cutoff)
            return;

        File.Delete(fullPath);

        _logger.LogInformation(
            "Deleted stale temporary file: {Path}",
            fullPath);
    }

    private static bool IsTemporaryPresentationUpload(string fileName)
    {
        return HasGuidFileName(fileName, ".pptx") || HasGuidFileName(fileName, ".ppt");
    }

    private static bool IsTemporaryConvertedPdf(string fileName)
    {
        return HasGuidFileName(fileName, ".pdf");
    }
    private static bool IsTemporaryDocumentUpload(string fileName)
    {
        return HasGuidFileName(fileName, ".docx")
               || HasGuidFileName(fileName, ".doc");
    }

    private static bool HasGuidFileName(
        string fileName,
        string expectedExtension)
    {
        if (!string.Equals(
            Path.GetExtension(fileName),
            expectedExtension,
            StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string nameWithoutExtension =
            Path.GetFileNameWithoutExtension(fileName);

        return Guid.TryParseExact(
            nameWithoutExtension,
            "D",
            out _);
    }
}