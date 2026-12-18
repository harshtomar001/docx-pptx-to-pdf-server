using PdfStudioApi.Configuration;

namespace PdfStudioApi.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Microsoft.AspNetCore.Http.Features;


public class StoragePathsTests
{
    [Fact]
    public void Constructor_DefaultOptions_ResolvesPathsRelativeToContentRoot()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = new StorageOptions();

            var paths = new StoragePaths(options, root);

            Assert.Equal(
                Path.GetFullPath("uploadPPT", root),
                paths.UploadDirectory);

            Assert.Equal(
                Path.GetFullPath("convertedPDF", root),
                paths.ConvertedDirectory);

            Assert.Equal(
                Path.GetFullPath("uploadDOC", root),
                paths.DocumentUploadDirectory);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void Constructor_CustomRelativePaths_ResolvesAllPathsCorrectly()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = new StorageOptions
            {
                UploadDirectory = "storage/presentations",
                ConvertedDirectory = "storage/output",
                DocumentUploadDirectory = "storage/documents"
            };

            var paths = new StoragePaths(options, root);

            Assert.Equal(
                Path.GetFullPath("storage/presentations", root),
                paths.UploadDirectory);

            Assert.Equal(
                Path.GetFullPath("storage/output", root),
                paths.ConvertedDirectory);

            Assert.Equal(
                Path.GetFullPath("storage/documents", root),
                paths.DocumentUploadDirectory);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void Constructor_AbsolutePaths_PreservesConfiguredLocations()
    {
        string root = CreateTemporaryDirectory();
        string externalRoot = CreateTemporaryDirectory();

        try
        {
            string uploadPath = Path.Combine(externalRoot, "uploads");
            string convertedPath = Path.Combine(externalRoot, "converted");
            string documentPath = Path.Combine(externalRoot, "documents");

            var options = new StorageOptions
            {
                UploadDirectory = uploadPath,
                ConvertedDirectory = convertedPath,
                DocumentUploadDirectory = documentPath
            };

            var paths = new StoragePaths(options, root);

            Assert.Equal(
                Path.GetFullPath(uploadPath),
                paths.UploadDirectory);

            Assert.Equal(
                Path.GetFullPath(convertedPath),
                paths.ConvertedDirectory);

            Assert.Equal(
                Path.GetFullPath(documentPath),
                paths.DocumentUploadDirectory);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
            DeleteTemporaryDirectory(externalRoot);
        }
    }

    [Fact]
    public void EnsureDirectoriesExist_CreatesAllConfiguredDirectories()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = new StorageOptions
            {
                UploadDirectory = "custom/uploads",
                ConvertedDirectory = "custom/converted",
                DocumentUploadDirectory = "custom/documents"
            };

            var paths = new StoragePaths(options, root);

            paths.EnsureDirectoriesExist();

            Assert.True(Directory.Exists(paths.UploadDirectory));
            Assert.True(Directory.Exists(paths.ConvertedDirectory));
            Assert.True(Directory.Exists(paths.DocumentUploadDirectory));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void Validate_EmptyUploadDirectory_ThrowsInvalidOperationException()
    {
        var options = new StorageOptions
        {
            UploadDirectory = ""
        };

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Fact]
    public void Validate_EmptyConvertedDirectory_ThrowsInvalidOperationException()
    {
        var options = new StorageOptions
        {
            ConvertedDirectory = ""
        };

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Fact]
    public void Validate_EmptyDocumentUploadDirectory_ThrowsInvalidOperationException()
    {
        var options = new StorageOptions
        {
            DocumentUploadDirectory = ""
        };

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("   ")]
    public void Validate_WhitespaceDirectory_ThrowsInvalidOperationException(
        string invalidPath)
    {
        var options = new StorageOptions
        {
            UploadDirectory = invalidPath
        };

        Assert.Throws<InvalidOperationException>(
            options.Validate);
    }

    [Theory]
    [InlineData("storage", "storage", "documents")]
    [InlineData("storage", "storage/output", "documents")]
    [InlineData("storage/uploads", "storage", "documents")]
    [InlineData("uploads", "converted", "uploads/documents")]
    [InlineData("uploads", "converted/documents", "converted")]
    [InlineData("storage/uploads", "storage/temp/../uploads", "documents")]
    public void Constructor_OverlappingDirectories_ThrowsInvalidOperationException(
        string uploadDirectory,
        string convertedDirectory,
        string documentDirectory)
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = new StorageOptions
            {
                UploadDirectory = uploadDirectory,
                ConvertedDirectory = convertedDirectory,
                DocumentUploadDirectory = documentDirectory
            };

            Assert.Throws<InvalidOperationException>(
                () => new StoragePaths(options, root));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void Constructor_SimilarDirectoryNames_DoesNotRejectValidPaths()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var options = new StorageOptions
            {
                UploadDirectory = "storage",
                ConvertedDirectory = "storage2",
                DocumentUploadDirectory = "documents"
            };

            var paths = new StoragePaths(options, root);

            Assert.NotNull(paths);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "PdfStudioStorageTests",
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