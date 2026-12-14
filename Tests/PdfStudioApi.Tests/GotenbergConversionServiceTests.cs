using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PdfStudioApi.Configuration;
using PdfStudioApi.ConversionService;
using Xunit;

namespace PdfStudioApi.Tests;

public sealed class GotenbergConversionServiceTests
{
    [Fact]
    public async Task ConvertPptxToPdfAsync_Success_SavesPdf()
    {
        string rootDirectory = CreateTemporaryDirectory();

        try
        {
            var storagePaths = CreateStoragePaths(rootDirectory);

            string inputPath = Path.Combine(
                rootDirectory,
                "sample.pptx");

            await File.WriteAllBytesAsync(
                inputPath,
                [1, 2, 3, 4, 5]);

            byte[] pdfBytes = Encoding.ASCII.GetBytes(
                "%PDF-1.7\nTest PDF content");

            var handler = new FakeHttpMessageHandler(
                (request, _) =>
                {
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal(
                        "/forms/libreoffice/convert",
                        request.RequestUri!.AbsolutePath);

                    Assert.Equal(
                        "multipart/form-data",
                        request.Content!.Headers.ContentType!.MediaType);

                    return Task.FromResult(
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
                        });
                });

            using var httpClient = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://localhost:3000")
            };

            var service = CreateService(httpClient, storagePaths);

            string outputPath = await service.ConvertPptxToPdfAsync(
                inputPath,
                CancellationToken.None);

            Assert.True(File.Exists(outputPath));

            Assert.Equal(
                pdfBytes,
                await File.ReadAllBytesAsync(outputPath));

            Assert.Equal(
                "sample.pdf",
                Path.GetFileName(outputPath));
        }
        finally
        {
            Directory.Delete(rootDirectory, true);
        }
    }

    [Fact]
    public async Task ConvertPptxToPdfAsync_RequestCancelled_PropagatesCancellation()
    {
        string rootDirectory = CreateTemporaryDirectory();

        try
        {
            var storagePaths = CreateStoragePaths(rootDirectory);

            string inputPath = Path.Combine(
                rootDirectory,
                "cancel-test.pptx");

            await File.WriteAllBytesAsync(
                inputPath,
                [1, 2, 3, 4, 5]);

            var requestStarted =
                new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

            var handler = new FakeHttpMessageHandler(
                async (_, cancellationToken) =>
                {
                    requestStarted.TrySetResult(true);

                    await Task.Delay(
                        Timeout.InfiniteTimeSpan,
                        cancellationToken);

                    throw new InvalidOperationException(
                        "The cancellation delay unexpectedly completed.");
                });

            using var httpClient = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://localhost:3000")
            };

            var service = CreateService(httpClient, storagePaths);

            using var cancellationSource =
                new CancellationTokenSource();

            var conversionTask = service.ConvertPptxToPdfAsync(
                inputPath,
                cancellationSource.Token);

            await requestStarted.Task.WaitAsync(
              TimeSpan.FromSeconds(5));

            cancellationSource.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await conversionTask);

            string expectedOutputPath = Path.Combine(
                storagePaths.ConvertedDirectory,
                "cancel-test.pdf");

            Assert.False(
                File.Exists(expectedOutputPath),
                "An output PDF unexpectedly remained after cancellation.");
        }
        finally
        {
            Directory.Delete(rootDirectory, true);
        }
    }

	[Fact]
public async Task ConvertPptxToPdfAsync_CancelledDuringResponseCopy_DeletesPartialPdf()
{
    string rootDirectory = CreateTemporaryDirectory();

    try
    {
        var storagePaths = CreateStoragePaths(rootDirectory);

        string inputPath = Path.Combine(
            rootDirectory,
            "partial-test.pptx");

        await File.WriteAllBytesAsync(inputPath, [1, 2, 3, 4, 5]);

        var blockingStream = new CancellationDuringReadStream(
            Encoding.ASCII.GetBytes("%PDF-1.7\nPartial content"));

        var handler = new FakeHttpMessageHandler(
            (_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(blockingStream)
                };

                response.Content.Headers.ContentType =
                    new MediaTypeHeaderValue("application/pdf");

                return Task.FromResult(response);
            });

        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost:3000")
        };

        var service = CreateService(httpClient, storagePaths);

        using var cancellationSource = new CancellationTokenSource();

        var conversionTask = service.ConvertPptxToPdfAsync(
            inputPath,
            cancellationSource.Token);

        await blockingStream.BlockingReadStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5));

        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await conversionTask);

        string expectedOutputPath = Path.Combine(
            storagePaths.ConvertedDirectory,
            "partial-test.pdf");

        Assert.False(
            File.Exists(expectedOutputPath),
            "The partially written PDF was not deleted after cancellation.");
    }
    finally
    {
        Directory.Delete(rootDirectory, true);
    }
}

    private static GotenbergConversionService CreateService(
        HttpClient httpClient,
        StoragePaths storagePaths)
    {
        return new GotenbergConversionService(
            httpClient,
            NullLogger<GotenbergConversionService>.Instance,
            storagePaths);
    }

    private static StoragePaths CreateStoragePaths(string rootDirectory)
    {
        var storagePaths = new StoragePaths(
            new StorageOptions(),
            rootDirectory);

        storagePaths.EnsureDirectoriesExist();

        return storagePaths;
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"GotenbergTests_{Guid.NewGuid():N}");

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
private sealed class CancellationDuringReadStream : Stream
{
    private readonly byte[] _prefix;
    private bool _prefixReturned;

    public TaskCompletionSource<bool> BlockingReadStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CancellationDuringReadStream(byte[] prefix)
    {
        _prefix = prefix;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        return ReadInternalAsync(buffer, cancellationToken);
    }

    private async ValueTask<int> ReadInternalAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        if (!_prefixReturned)
        {
            _prefixReturned = true;

            int count = Math.Min(buffer.Length, _prefix.Length);

            _prefix.AsMemory(0, count).CopyTo(buffer);

            return count;
        }

        BlockingReadStarted.TrySetResult(true);

        await Task.Delay(
            Timeout.InfiniteTimeSpan,
            cancellationToken);

        return 0;
    }

    public override void Flush() =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException();

    public override void SetLength(long value) =>
        throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
}

