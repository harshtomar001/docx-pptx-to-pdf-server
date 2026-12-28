using Microsoft.Extensions.Logging.Abstractions;
using PdfStudioApi.Configuration;
using PdfStudioApi.ConversionService;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class LibreOfficeReadinessCheckTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(
        Path.GetTempPath(),
        $"LibreOfficeReadinessTests_{Guid.NewGuid():N}");

    public LibreOfficeReadinessCheckTests()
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
    public async Task IsReadyAsync_ReturnsTrue_WhenExecutableAndDirectoriesAreValid()
    {
        string fakeExecutable = Path.Combine(_rootDir, OperatingSystem.IsWindows() ? "soffice.cmd" : "soffice");
        await File.WriteAllTextAsync(fakeExecutable, string.Empty);

        var storageOptions = new StorageOptions
        {
            UploadDirectory = Path.Combine(_rootDir, "uploadPPT"),
            DocumentUploadDirectory = Path.Combine(_rootDir, "uploadDOC"),
            ConvertedDirectory = Path.Combine(_rootDir, "convertedPDF")
        };
        var storagePaths = new StoragePaths(storageOptions, _rootDir);
        var loOptions = new LibreOfficeOptions
        {
            ExecutablePath = fakeExecutable,
            ProfileRootDirectory = Path.Combine(_rootDir, "profiles")
        };

        var check = new LibreOfficeReadinessCheck(
            loOptions,
            storagePaths,
            NullLogger<LibreOfficeReadinessCheck>.Instance);

        bool ready = await check.IsReadyAsync(CancellationToken.None);

        Assert.True(ready);
    }

    [Fact]
    public async Task IsReadyAsync_ReturnsFalse_WhenExecutableDoesNotExist()
    {
        var storagePaths = new StoragePaths(new StorageOptions(), _rootDir);
        var loOptions = new LibreOfficeOptions
        {
            ExecutablePath = Path.Combine(_rootDir, "nonexistent-soffice"),
            ProfileRootDirectory = Path.Combine(_rootDir, "profiles")
        };

        var check = new LibreOfficeReadinessCheck(
            loOptions,
            storagePaths,
            NullLogger<LibreOfficeReadinessCheck>.Instance);

        bool ready = await check.IsReadyAsync(CancellationToken.None);

        Assert.False(ready);
    }

    [Fact]
    public async Task IsReadyAsync_ThrowsOperationCanceled_WhenTokenAlreadyCancelled()
    {
        var storagePaths = new StoragePaths(new StorageOptions(), _rootDir);
        var loOptions = new LibreOfficeOptions();
        var check = new LibreOfficeReadinessCheck(
            loOptions,
            storagePaths,
            NullLogger<LibreOfficeReadinessCheck>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => check.IsReadyAsync(cts.Token));
    }
}
