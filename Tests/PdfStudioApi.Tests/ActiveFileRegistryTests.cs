using PdfStudioApi.Storage;
using Xunit;

namespace PdfStudioApi.Tests;

public class ActiveFileRegistryTests
{
    [Fact]
    public void RegisterActiveFile_PreventsCleanupClaim()
    {
        var registry = new ActiveFileRegistry();
        string path = Path.Combine(
            Path.GetTempPath(),
            Guid.NewGuid().ToString("N"),
            "sample.pdf"
        );

        using var ownership = registry.RegisterActiveFile(path);

        IDisposable? claim = registry.TryClaimForCleanup(path);

        Assert.Null(claim);
    }

    [Fact]
    public void DisposeOwnership_AllowsCleanupClaim()
    {
        var registry = new ActiveFileRegistry();
        string path = Path.Combine(
            Path.GetTempPath(),
            Guid.NewGuid().ToString("N"),
            "sample.pdf"
        );

        var ownership = registry.RegisterActiveFile(path);

        ownership.Dispose();

        using IDisposable? claim =
            registry.TryClaimForCleanup(path);

        Assert.NotNull(claim);
    }

    [Fact]
    public void CleanupClaim_PreventsActiveRegistration()
    {
        var registry = new ActiveFileRegistry();
        string path = Path.Combine(
            Path.GetTempPath(),
            Guid.NewGuid().ToString("N"),
            "sample.pdf"
        );

        using var claim = registry.TryClaimForCleanup(path);

        Assert.NotNull(claim);

        Assert.Throws<InvalidOperationException>(
            () => registry.RegisterActiveFile(path)
        );
    }

    [Fact]
    public void DisposeCleanupClaim_AllowsActiveRegistration()
    {
        var registry = new ActiveFileRegistry();
        string path = Path.Combine(
            Path.GetTempPath(),
            Guid.NewGuid().ToString("N"),
            "sample.pdf"
        );

        var claim = registry.TryClaimForCleanup(path);

        Assert.NotNull(claim);

        claim.Dispose();

        using var ownership = registry.RegisterActiveFile(path);

        Assert.NotNull(ownership);
    }

    [Fact]
    public void RegisterActiveFile_DuplicateRegistration_Throws()
    {
        var registry = new ActiveFileRegistry();
        string path = Path.Combine(
            Path.GetTempPath(),
            Guid.NewGuid().ToString("N"),
            "sample.pdf"
        );

        using var first = registry.RegisterActiveFile(path);

        Assert.Throws<InvalidOperationException>(
            () => registry.RegisterActiveFile(path)
        );
    }

    [Fact]
    public void RegisterActiveFile_NormalizesPaths()
    {
        var registry = new ActiveFileRegistry();

        string root = Path.Combine(
            Path.GetTempPath(),
            Guid.NewGuid().ToString("N")
        );

        string originalPath = Path.Combine(root, "sample.pdf");

        string equivalentPath = Path.Combine(
            root,
            "folder",
            "..",
            "sample.pdf"
        );

        using var ownership =
            registry.RegisterActiveFile(originalPath);

        Assert.Null(
            registry.TryClaimForCleanup(equivalentPath)
        );
    }

    [Fact]
    public void OwnershipLease_DisposeMultipleTimes_IsSafe()
    {
        var registry = new ActiveFileRegistry();

        string path = Path.Combine(
            Path.GetTempPath(),
            Guid.NewGuid().ToString("N"),
            "sample.pdf"
        );

        var ownership = registry.RegisterActiveFile(path);

        ownership.Dispose();
        ownership.Dispose();

        using var claim = registry.TryClaimForCleanup(path);

        Assert.NotNull(claim);
    }
}