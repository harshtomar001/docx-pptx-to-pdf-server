using PdfStudioApi.Configuration;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class GotenbergOptionsTests
{
    [Fact]
    public void Validate_MissingBaseUrl_ThrowsInvalidOperationException()
    {
        var options = new GotenbergOptions();

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("   ")]
    public void Validate_EmptyOrWhitespaceBaseUrl_ThrowsInvalidOperationException(
        string baseUrl)
    {
        var options = new GotenbergOptions
        {
            BaseUrl = baseUrl
        };

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("localhost:3000")]
    [InlineData("/gotenberg")]
    public void Validate_InvalidOrRelativeUrl_ThrowsInvalidOperationException(
        string baseUrl)
    {
        var options = new GotenbergOptions
        {
            BaseUrl = baseUrl
        };

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Fact]
    public void Validate_FtpUrl_ThrowsInvalidOperationException()
    {
        var options = new GotenbergOptions
        {
            BaseUrl = "ftp://localhost:3000"
        };

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Theory]
    [InlineData("http://localhost:3000")]
    [InlineData("https://gotenberg.example.com")]
    public void Validate_ValidHttpUrl_DoesNotThrow(
        string baseUrl)
    {
        var options = new GotenbergOptions
        {
            BaseUrl = baseUrl
        };

        options.Validate();

        Assert.Equal(baseUrl, options.BaseUrl);
    }
}