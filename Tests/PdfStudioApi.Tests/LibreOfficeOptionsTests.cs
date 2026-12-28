using PdfStudioApi.Configuration;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class LibreOfficeOptionsTests
{
    [Fact]
    public void Validate_DefaultOptions_Succeeds()
    {
        var options = new LibreOfficeOptions();
        options.Validate();
        Assert.Equal(LibreOfficeOptions.DefaultTimeoutSeconds, options.TimeoutSeconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-120)]
    public void Validate_NonPositiveTimeout_ThrowsInvalidOperationException(int timeoutSeconds)
    {
        var options = new LibreOfficeOptions { TimeoutSeconds = timeoutSeconds };
        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    [Fact]
    public void ResolveExecutablePath_ReturnsConfiguredPath_WhenSet()
    {
        var options = new LibreOfficeOptions { ExecutablePath = " /usr/bin/soffice " };
        Assert.Equal("/usr/bin/soffice", options.ResolveExecutablePath());
    }

    [Fact]
    public void ResolveExecutablePath_ReturnsOsDefault_WhenUnset()
    {
        var options = new LibreOfficeOptions { ExecutablePath = null };
        string resolved = options.ResolveExecutablePath();

        if (OperatingSystem.IsWindows())
        {
            Assert.EndsWith("soffice.com", resolved, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Equal("soffice", resolved);
        }
    }

    [Fact]
    public void ResolveProfileRootDirectory_ReturnsDefaultUnderTemp_WhenUnset()
    {
        var options = new LibreOfficeOptions { ProfileRootDirectory = null };
        string resolved = options.ResolveProfileRootDirectory();
        Assert.Equal(Path.Combine(Path.GetTempPath(), "PdfStudioLibreOffice"), resolved);
    }
}
