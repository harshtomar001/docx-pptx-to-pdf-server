using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PdfStudioApi.Configuration;
using PdfStudioApi.ConversionService;
using PdfStudioApi.Storage;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class LibreOfficeConversionServiceTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(
        Path.GetTempPath(),
        $"LibreOfficeServiceTests_{Guid.NewGuid():N}");

    public LibreOfficeConversionServiceTests()
    {
        Directory.CreateDirectory(_rootDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }

    [Fact]
    public void ProgramDi_RegistersLibreOfficeConversionServiceAndReadinessCheck()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var scope = factory.Services.CreateScope();

        var conversionService = scope.ServiceProvider.GetRequiredService<IConversionService>();
        var readinessCheck = scope.ServiceProvider.GetRequiredService<IConversionReadinessCheck>();

        Assert.IsType<LibreOfficeConversionService>(conversionService);
        Assert.IsType<LibreOfficeReadinessCheck>(readinessCheck);
    }

    [Fact]
    public async Task ConvertDocxToPdfAsync_Succeeds_WhenProcessWritesValidPdfAndCleansProfile()
    {
        var (service, inputPath, storagePaths, profileRoot) = CreateHarness(
            scriptBodyWindows: "@echo off\r\nsetlocal enabledelayedexpansion\r\nset \"outdir=\"\r\nset \"in=\"\r\n:loop\r\nif \"%~1\"==\"\" goto done\r\nif \"%~1\"==\"--outdir\" (\r\n  set \"outdir=%~2\"\r\n  shift\r\n  shift\r\n  goto loop\r\n)\r\nset \"in=%~1\"\r\nshift\r\ngoto loop\r\n:done\r\nfor %%F in (\"%in%\") do set \"base=%%~nF\"\r\necho %%PDF-1.4> \"%outdir%\\%base%.pdf\"\r\nexit /b 0\r\n",
            scriptBodyUnix: "#!/bin/sh\noutdir=\"\"\nin=\"\"\nwhile [ $# -gt 0 ]; do\n  if [ \"$1\" = \"--outdir\" ]; then\n    outdir=\"$2\"\n    shift 2\n    continue\n  fi\n  in=\"$1\"\n  shift\ndone\nbase=$(basename \"$in\" | sed 's/\\.[^.]*$//')\nprintf '%%PDF-1.4\\n' > \"$outdir/$base.pdf\"\nexit 0\n",
            extension: ".docx");

        string pdfPath = await service.ConvertDocxToPdfAsync(inputPath, CancellationToken.None);

        Assert.True(File.Exists(pdfPath));
        Assert.StartsWith(storagePaths.ConvertedDirectory, pdfPath, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetDirectories(profileRoot));
    }

    [Fact]
    public async Task ConvertPptxToPdfAsync_ThrowsInvalidOperation_WhenExitCodeIsNonZero()
    {
        var (service, inputPath, _, profileRoot) = CreateHarness(
            scriptBodyWindows: "@echo off\r\necho conversion error 1>&2\r\nexit /b 1\r\n",
            scriptBodyUnix: "#!/bin/sh\necho 'conversion error' >&2\nexit 1\n",
            extension: ".pptx");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConvertPptxToPdfAsync(inputPath, CancellationToken.None));

        Assert.Empty(Directory.GetDirectories(profileRoot));
    }

    [Fact]
    public async Task ConvertPptxToPdfAsync_ThrowsInvalidOperation_WhenOutputPdfHasInvalidSignature()
    {
        var (service, inputPath, storagePaths, profileRoot) = CreateHarness(
            scriptBodyWindows: "@echo off\r\nsetlocal enabledelayedexpansion\r\nset \"outdir=\"\r\nset \"in=\"\r\n:loop\r\nif \"%~1\"==\"\" goto done\r\nif \"%~1\"==\"--outdir\" (\r\n  set \"outdir=%~2\"\r\n  shift\r\n  shift\r\n  goto loop\r\n)\r\nset \"in=%~1\"\r\nshift\r\ngoto loop\r\n:done\r\nfor %%F in (\"%in%\") do set \"base=%%~nF\"\r\necho NOTAPDF> \"%outdir%\\%base%.pdf\"\r\nexit /b 0\r\n",
            scriptBodyUnix: "#!/bin/sh\noutdir=\"\"\nin=\"\"\nwhile [ $# -gt 0 ]; do\n  if [ \"$1\" = \"--outdir\" ]; then\n    outdir=\"$2\"\n    shift 2\n    continue\n  fi\n  in=\"$1\"\n  shift\ndone\nbase=$(basename \"$in\" | sed 's/\\.[^.]*$//')\nprintf 'NOTAPDF' > \"$outdir/$base.pdf\"\nexit 0\n",
            extension: ".pptx");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConvertPptxToPdfAsync(inputPath, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(storagePaths.ConvertedDirectory));
        Assert.Empty(Directory.GetDirectories(profileRoot));
    }

    [Fact]
    public async Task ConvertDocxToPdfAsync_ThrowsTimeoutException_AndKillsProcessTree_WhenTimeoutExpires()
    {
        var (service, inputPath, _, profileRoot) = CreateHarness(
            scriptBodyWindows: "@echo off\r\npowershell -NoProfile -Command \"Start-Sleep -Seconds 10\"\r\nexit /b 0\r\n",
            scriptBodyUnix: "#!/bin/sh\nsleep 10\nexit 0\n",
            extension: ".docx",
            timeoutSeconds: 1);

        await Assert.ThrowsAsync<TimeoutException>(
            () => service.ConvertDocxToPdfAsync(inputPath, CancellationToken.None));

        Assert.Empty(Directory.GetDirectories(profileRoot));
    }

    [Fact]
    public async Task ConvertDocxToPdfAsync_ThrowsOperationCanceled_WhenCancelled()
    {
        var (service, inputPath, _, profileRoot) = CreateHarness(
            scriptBodyWindows: "@echo off\r\npowershell -NoProfile -Command \"Start-Sleep -Seconds 10\"\r\nexit /b 0\r\n",
            scriptBodyUnix: "#!/bin/sh\nsleep 10\nexit 0\n",
            extension: ".docx",
            timeoutSeconds: 30);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ConvertDocxToPdfAsync(inputPath, cts.Token));

        Assert.Empty(Directory.GetDirectories(profileRoot));
    }

    [Fact]
    public async Task TemporaryFileCleanupService_DeletesStaleOrphanedLibreOfficeProfiles()
    {
        var storageOptions = new StorageOptions
        {
            UploadDirectory = Path.Combine(_rootDir, "uploadPPT"),
            DocumentUploadDirectory = Path.Combine(_rootDir, "uploadDOC"),
            ConvertedDirectory = Path.Combine(_rootDir, "convertedPDF"),
            CleanupEnabled = true,
            CleanupIntervalMinutes = 15,
            MinimumFileAgeHours = 2
        };
        var storagePaths = new StoragePaths(storageOptions, _rootDir);
        storagePaths.EnsureDirectoriesExist();

        string profileRoot = Path.Combine(_rootDir, "profiles");
        string staleProfile = Path.Combine(profileRoot, Guid.NewGuid().ToString("N"));
        string freshProfile = Path.Combine(profileRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staleProfile);
        Directory.CreateDirectory(freshProfile);
        await File.WriteAllTextAsync(Path.Combine(staleProfile, "lock"), "stale");
        Directory.SetLastWriteTimeUtc(staleProfile, DateTime.UtcNow.AddHours(-3));

        var loOptions = new LibreOfficeOptions { ProfileRootDirectory = profileRoot };

        var cleanupService = new TemporaryFileCleanupService(
            storageOptions,
            storagePaths,
            new ActiveFileRegistry(),
            NullLogger<TemporaryFileCleanupService>.Instance,
            loOptions);

        await cleanupService.StartAsync(CancellationToken.None);
        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (Directory.Exists(staleProfile) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }
        }
        finally
        {
            await cleanupService.StopAsync(CancellationToken.None);
        }

        Assert.False(Directory.Exists(staleProfile));
        Assert.True(Directory.Exists(freshProfile));
    }

    private (LibreOfficeConversionService Service, string InputPath, StoragePaths StoragePaths, string ProfileRoot) CreateHarness(
        string scriptBodyWindows,
        string scriptBodyUnix,
        string extension,
        int timeoutSeconds = 10)
    {
        var storageOptions = new StorageOptions
        {
            UploadDirectory = Path.Combine(_rootDir, "uploadPPT"),
            DocumentUploadDirectory = Path.Combine(_rootDir, "uploadDOC"),
            ConvertedDirectory = Path.Combine(_rootDir, "convertedPDF")
        };
        var storagePaths = new StoragePaths(storageOptions, _rootDir);
        storagePaths.EnsureDirectoriesExist();

        string profileRoot = Path.Combine(_rootDir, "profiles");
        Directory.CreateDirectory(profileRoot);

        string scriptPath = Path.Combine(
            _rootDir,
            OperatingSystem.IsWindows() ? "fake_soffice.cmd" : "fake_soffice.sh");

        File.WriteAllText(scriptPath, OperatingSystem.IsWindows() ? scriptBodyWindows : scriptBodyUnix);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        string inputDir = extension is ".doc" or ".docx"
            ? storagePaths.DocumentUploadDirectory
            : storagePaths.UploadDirectory;

        string inputPath = Path.Combine(inputDir, $"{Guid.NewGuid():D}{extension}");
        File.WriteAllText(inputPath, "dummy office payload");

        var loOptions = new LibreOfficeOptions
        {
            ExecutablePath = scriptPath,
            TimeoutSeconds = timeoutSeconds,
            ProfileRootDirectory = profileRoot
        };

        var service = new LibreOfficeConversionService(
            storagePaths,
            new ConversionLimitsOptions(),
            loOptions,
            NullLogger<LibreOfficeConversionService>.Instance);

        return (service, inputPath, storagePaths, profileRoot);
    }
}
