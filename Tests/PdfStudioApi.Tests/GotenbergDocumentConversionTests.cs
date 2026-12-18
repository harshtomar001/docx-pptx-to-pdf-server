using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PdfStudioApi.Configuration;
using PdfStudioApi.ConversionService;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class GotenbergDocumentConversionTests
{
    [Theory]
    [InlineData(
        ".docx",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData(
        ".doc",
        "application/msword")]
    public async Task ConvertDocxToPdfAsync_ValidDocument_ConvertsSuccessfully(
        string extension,
        string expectedContentType)
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var storage = CreateStoragePaths(root);

            string inputPath = Path.Combine(
                root,
                "sample" + extension);

            await File.WriteAllBytesAsync(
                inputPath,
                [1, 2, 3, 4, 5]);

            byte[] pdfBytes = Encoding.ASCII.GetBytes(
                "%PDF-1.7\nDocument PDF");

            var handler = new FakeHttpMessageHandler(
                async (request, _) =>
                {
                    Assert.Equal(HttpMethod.Post, request.Method);

                    Assert.Equal(
                        "/forms/libreoffice/convert",
                        request.RequestUri!.AbsolutePath);

                    Assert.IsType<MultipartFormDataContent>(
                        request.Content);

                    MultipartFormDataContent multipart =
                        (MultipartFormDataContent)request.Content!;

                    HttpContent filePart =
                        Assert.Single(multipart);

                    Assert.Equal(
                        expectedContentType,
                        filePart.Headers.ContentType!.MediaType);

                    Assert.Equal(
                        "files",
                        filePart.Headers.ContentDisposition!.Name!.Trim('"'));

                    Assert.Equal(
                        "sample" + extension,
                        filePart.Headers.ContentDisposition.FileName!.Trim('"'));

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(pdfBytes)
                        {
                            Headers =
                            {
                                ContentType =
                                    new MediaTypeHeaderValue("application/pdf")
                            }
                        }
                    };
                });

            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://localhost:3000")
            };

            var service = CreateService(client, storage);

            string outputPath =
                await service.ConvertDocxToPdfAsync(
                    inputPath,
                    CancellationToken.None);

            Assert.True(File.Exists(outputPath));

            Assert.Equal(
                "sample.pdf",
                Path.GetFileName(outputPath));

            Assert.Equal(
                pdfBytes,
                await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConvertDocxToPdfAsync_UnsupportedExtension_Throws()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var storage = CreateStoragePaths(root);

            string inputPath = Path.Combine(root, "sample.txt");

            await File.WriteAllTextAsync(inputPath, "Not an Office document.");

            using var client = new HttpClient(
                new FakeHttpMessageHandler(
                    (_, _) => throw new InvalidOperationException(
                        "HTTP request should not be sent.")))
            {
                BaseAddress = new Uri("http://localhost:3000")
            };

            var service = CreateService(client, storage);

            await Assert.ThrowsAsync<NotSupportedException>(
                async () => await service.ConvertDocxToPdfAsync(
                    inputPath,
                    CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConvertDocxToPdfAsync_MissingInput_ThrowsFileNotFound()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var storage = CreateStoragePaths(root);

            string inputPath = Path.Combine(root, "missing.docx");

            using var client = new HttpClient(
                new FakeHttpMessageHandler(
                    (_, _) => throw new InvalidOperationException(
                        "HTTP request should not be sent.")))
            {
                BaseAddress = new Uri("http://localhost:3000")
            };

            var service = CreateService(client, storage);

            await Assert.ThrowsAsync<FileNotFoundException>(
                async () => await service.ConvertDocxToPdfAsync(
                    inputPath,
                    CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConvertDocxToPdfAsync_OutputExceedsLimit_DeletesPartialPdf()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var storage = CreateStoragePaths(root);

            string inputPath = Path.Combine(root, "large.docx");

            await File.WriteAllBytesAsync(
                inputPath,
                [1, 2, 3, 4, 5]);

            byte[] pdfBytes = Encoding.ASCII.GetBytes(
                "%PDF-1.7\nThis PDF exceeds the configured limit.");

            var limits = new ConversionLimitsOptions
            {
                MaxGeneratedPdfSizeBytes = 10
            };

            var handler = new FakeHttpMessageHandler(
                (_, _) => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(pdfBytes)
                        {
                            Headers =
                            {
                                ContentType =
                                    new MediaTypeHeaderValue("application/pdf")
                            }
                        }
                    }));

            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://localhost:3000")
            };

            var service = CreateService(client, storage, limits);

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await service.ConvertDocxToPdfAsync(
                    inputPath,
                    CancellationToken.None));

            string outputPath = Path.Combine(
                storage.ConvertedDirectory,
                "large.pdf");

            Assert.False(File.Exists(outputPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConvertDocxToPdfAsync_InvalidPdfSignature_DeletesOutput()
    {
        string root = CreateTemporaryDirectory();

        try
        {
            var storage = CreateStoragePaths(root);

            string inputPath = Path.Combine(root, "invalid.docx");

            await File.WriteAllBytesAsync(
                inputPath,
                [1, 2, 3, 4, 5]);

            byte[] invalidPdf = Encoding.ASCII.GetBytes(
                "NOT-A-PDF-FILE");

            var handler = new FakeHttpMessageHandler(
                (_, _) => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(invalidPdf)
                        {
                            Headers =
                            {
                                ContentType =
                                    new MediaTypeHeaderValue("application/pdf")
                            }
                        }
                    }));

            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://localhost:3000")
            };

            var service = CreateService(client, storage);

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await service.ConvertDocxToPdfAsync(
                    inputPath,
                    CancellationToken.None));

            string outputPath = Path.Combine(
                storage.ConvertedDirectory,
                "invalid.pdf");

            Assert.False(File.Exists(outputPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static GotenbergConversionService CreateService(
        HttpClient client,
        StoragePaths storage,
        ConversionLimitsOptions? limits = null)
    {
        return new GotenbergConversionService(
            client,
            NullLogger<GotenbergConversionService>.Instance,
            storage,
            limits ?? new ConversionLimitsOptions());
    }

    private static StoragePaths CreateStoragePaths(string root)
    {
        var storage = new StoragePaths(
            new StorageOptions(),
            root);

        storage.EnsureDirectoriesExist();

        return storage;
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "GotenbergDocumentTests_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(path);

        return path;
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<
            HttpRequestMessage,
            CancellationToken,
            Task<HttpResponseMessage>> _handler;

        public FakeHttpMessageHandler(
            Func<HttpRequestMessage,
                CancellationToken,
                Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return _handler(request, cancellationToken);
        }
    }
}
