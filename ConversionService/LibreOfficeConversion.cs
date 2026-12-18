using System.Diagnostics;
using System.Text;
using PdfStudioApi.Configuration;

namespace PdfStudioApi.ConversionService;

public sealed class LibreOfficeConversionService : IConversionService
{
    private const int DefaultTimeoutSeconds = 180;
    private const int BufferSize = 81920;
    private const string PdfSignature = "%PDF-";

    private readonly StoragePaths _storagePaths;
    private readonly ConversionLimitsOptions _conversionLimits;
    private readonly ILogger<LibreOfficeConversionService> _logger;
    private readonly IConfiguration _configuration;

    public LibreOfficeConversionService(
        StoragePaths storagePaths,
        ConversionLimitsOptions conversionLimits,
        ILogger<LibreOfficeConversionService> logger,
        IConfiguration configuration)
    {
        _storagePaths = storagePaths;
        _conversionLimits = conversionLimits;
        _logger = logger;
        _configuration = configuration;
    }

    public Task<string> ConvertPptxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken)
    {
        return ConvertOfficeToPdfAsync(
            inputPath,
            new[] { ".ppt", ".pptx" },
            cancellationToken);
    }

    public Task<string> ConvertDocxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken)
    {
        return ConvertOfficeToPdfAsync(
            inputPath,
            new[] { ".doc", ".docx" },
            cancellationToken);
    }

    private async Task<string> ConvertOfficeToPdfAsync(
        string inputPath,
        string[] supportedExtensions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new ArgumentException(
                "Input path cannot be empty.",
                nameof(inputPath));
        }

        inputPath = Path.GetFullPath(inputPath);

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException(
                "Input Office document was not found.",
                inputPath);
        }

        string extension =
            Path.GetExtension(inputPath).ToLowerInvariant();

        if (!supportedExtensions.Contains(
                extension,
                StringComparer.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"The file extension '{extension}' is not supported.");
        }

        string outputDirectory = _storagePaths.ConvertedDirectory;

        Directory.CreateDirectory(outputDirectory);

        string fileName =
            Path.GetFileNameWithoutExtension(inputPath);

        string outputPdfPath = Path.Combine(
            outputDirectory,
            fileName + ".pdf");

        string executablePath = GetLibreOfficeExecutable();

        int timeoutSeconds =
            _configuration.GetValue<int?>(
                "LibreOffice:TimeoutSeconds")
            ?? DefaultTimeoutSeconds;

        if (timeoutSeconds <= 0)
        {
            throw new InvalidOperationException(
                "LibreOffice timeout must be greater than zero.");
        }

        string profileDirectory = Path.Combine(
            Path.GetTempPath(),
            "PdfStudioLibreOffice",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(profileDirectory);

        var stopwatch = Stopwatch.StartNew();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = profileDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            // Isolated LibreOffice profile prevents concurrent
            // conversions from sharing the same user profile.
            string profileUri =
                new Uri(profileDirectory + Path.DirectorySeparatorChar)
                    .AbsoluteUri;

            startInfo.ArgumentList.Add(
                $"-env:UserInstallation={profileUri}");

            startInfo.ArgumentList.Add("--headless");
            startInfo.ArgumentList.Add("--nologo");
            startInfo.ArgumentList.Add("--nodefault");
            startInfo.ArgumentList.Add("--nofirststartwizard");
            startInfo.ArgumentList.Add("--convert-to");
            startInfo.ArgumentList.Add("pdf");
            startInfo.ArgumentList.Add("--outdir");
            startInfo.ArgumentList.Add(outputDirectory);
            startInfo.ArgumentList.Add(inputPath);

            using var process = new Process
            {
                StartInfo = startInfo
            };

            _logger.LogInformation(
                "LibreOffice conversion started. File: {FileName}, " +
                "Extension: {Extension}",
                Path.GetFileName(inputPath),
                extension);

            if (!process.Start())
            {
                throw new InvalidOperationException(
                    "LibreOffice process could not be started.");
            }

            // Drain both redirected streams concurrently to prevent
            // process deadlocks caused by full output buffers.
            Task<string> stdoutTask =
                process.StandardOutput.ReadToEndAsync();

            Task<string> stderrTask =
                process.StandardError.ReadToEndAsync();

            using var timeoutCts =
                new CancellationTokenSource(
                    TimeSpan.FromSeconds(timeoutSeconds));

            using var linkedCts =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                    // Process already exited.
                }

                try
                {
                    await process.WaitForExitAsync(
                        CancellationToken.None);
                }
                catch
                {
                    // Preserve the original cancellation or timeout.
                }

                await Task.WhenAll(stdoutTask, stderrTask);

                cancellationToken.ThrowIfCancellationRequested();

                throw new TimeoutException(
                    $"LibreOffice conversion exceeded " +
                    $"{timeoutSeconds} seconds.");
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                _logger.LogWarning(
                    "LibreOffice exited unsuccessfully. ExitCode: {ExitCode}, " +
                    "Error: {Error}",
                    process.ExitCode,
                    Truncate(stderr, 2000));

                throw new InvalidOperationException(
                    $"LibreOffice conversion failed with exit code " +
                    $"{process.ExitCode}.");
            }

            if (!File.Exists(outputPdfPath))
            {
                _logger.LogWarning(
                    "LibreOffice did not generate the expected PDF. " +
                    "Output: {Output}",
                    Truncate(stdout, 1000));

                throw new InvalidOperationException(
                    "LibreOffice completed without generating the expected PDF.");
            }

            await ValidateGeneratedPdfAsync(
                outputPdfPath,
                cancellationToken);

            stopwatch.Stop();

            _logger.LogInformation(
                "LibreOffice conversion completed. File: {FileName}, " +
                "DurationMs: {DurationMs}, OutputSizeBytes: {OutputSizeBytes}",
                Path.GetFileName(inputPath),
                stopwatch.ElapsedMilliseconds,
                new FileInfo(outputPdfPath).Length);

            return outputPdfPath;
        }
        catch
        {
            stopwatch.Stop();

            try
            {
                if (File.Exists(outputPdfPath))
                {
                    File.Delete(outputPdfPath);
                }
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(
                    cleanupException,
                    "Failed to remove partial LibreOffice output.");
            }

            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(profileDirectory))
                {
                    Directory.Delete(
                        profileDirectory,
                        recursive: true);
                }
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(
                    cleanupException,
                    "Failed to remove temporary LibreOffice profile.");
            }
        }
    }

    private async Task ValidateGeneratedPdfAsync(
        string outputPdfPath,
        CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(outputPdfPath);

        if (!fileInfo.Exists || fileInfo.Length < 5)
        {
            throw new InvalidOperationException(
                "LibreOffice generated an empty or invalid PDF.");
        }

        if (fileInfo.Length >
            _conversionLimits.MaxGeneratedPdfSizeBytes)
        {
            throw new InvalidOperationException(
                "Generated PDF exceeded the configured size limit.");
        }

        await using var stream = new FileStream(
            outputPdfPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous);

        byte[] signature = new byte[5];

        await stream.ReadExactlyAsync(
            signature,
            cancellationToken);

        string header = Encoding.ASCII.GetString(signature);

        if (!string.Equals(
                header,
                PdfSignature,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Generated file does not contain a valid PDF signature.");
        }
    }

    private string GetLibreOfficeExecutable()
    {
        string? configuredPath =
            _configuration["LibreOffice:ExecutablePath"];

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath;
        }

        if (OperatingSystem.IsWindows())
        {
            string windowsPath =
                Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.ProgramFiles),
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

    private static string Truncate(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maximumLength
            ? value
            : value[..maximumLength];
    }
}
