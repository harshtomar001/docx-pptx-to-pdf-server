using PdfStudioApi.Configuration;

namespace PdfStudioApi.ConversionService;

public interface IConversionReadinessCheck
{
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
}

public sealed class LibreOfficeReadinessCheck : IConversionReadinessCheck
{
    private readonly LibreOfficeOptions _libreOfficeOptions;
    private readonly StoragePaths _storagePaths;
    private readonly ILogger<LibreOfficeReadinessCheck> _logger;

    public LibreOfficeReadinessCheck(
        LibreOfficeOptions libreOfficeOptions,
        StoragePaths storagePaths,
        ILogger<LibreOfficeReadinessCheck> logger)
    {
        _libreOfficeOptions = libreOfficeOptions;
        _storagePaths = storagePaths;
        _logger = logger;
    }

    public Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            _libreOfficeOptions.Validate();

            string executablePath = _libreOfficeOptions.ResolveExecutablePath();
            if (!IsExecutableAvailable(executablePath))
            {
                _logger.LogWarning("LibreOffice readiness check failed: executable not found.");
                return Task.FromResult(false);
            }

            string profileRoot = _libreOfficeOptions.ResolveProfileRootDirectory();
            string[] directories =
            [
                _storagePaths.UploadDirectory,
                _storagePaths.DocumentUploadDirectory,
                _storagePaths.ConvertedDirectory,
                profileRoot
            ];

            foreach (string directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsDirectoryWritable(directory))
                {
                    _logger.LogWarning("LibreOffice readiness check failed: storage directory is not writable.");
                    return Task.FromResult(false);
                }
            }

            return Task.FromResult(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LibreOffice readiness check failed unexpectedly.");
            return Task.FromResult(false);
        }
    }

    private static bool IsExecutableAvailable(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        if (Path.IsPathRooted(executablePath) ||
            executablePath.Contains(Path.DirectorySeparatorChar) ||
            executablePath.Contains(Path.AltDirectorySeparatorChar))
        {
            return File.Exists(executablePath);
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        string[] candidates = OperatingSystem.IsWindows() && !Path.HasExtension(executablePath)
            ? [$"{executablePath}.com", $"{executablePath}.exe", executablePath]
            : [executablePath];

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (string candidate in candidates)
            {
                string fullPath = Path.Combine(dir, candidate);
                if (File.Exists(fullPath))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsDirectoryWritable(string directory)
    {
        Directory.CreateDirectory(directory);
        string probePath = Path.Combine(directory, $".ready-{Guid.NewGuid():N}.tmp");

        using (FileStream fs = new(
            probePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1,
            FileOptions.DeleteOnClose))
        {
            fs.WriteByte(0);
        }

        return true;
    }
}
