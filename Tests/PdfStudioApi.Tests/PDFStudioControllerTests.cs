namespace PdfStudioApi.Tests;

using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PdfStudioApi.Controllers;
using PdfStudioApi.Validation;
using PdfStudioApi.ConversionService;
using Xunit;
using Microsoft.AspNetCore.Http.Features;
using PdfStudioApi.Configuration;
using PdfStudioApi.Storage;


[Collection("Controller tests")]
public sealed class PDFStudioControllerTests:  IDisposable
{
    private readonly string _rootDirectory = Path.Combine(
        Path.GetTempPath(),
        $"PDFStudioControllerTests_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }


    [Fact]
    public async Task EmptyUpload_ReturnsBadRequest()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = new MemoryStream();

        var file = new FormFile(stream, 0, 0, "file", "empty.pptx");

        var result = await controller.ConvertPptxToPdf(file, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, fakeService.CallCount);
    }

    [Fact]
    public async Task UnsupportedExtension_ReturnsBadRequest()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = new MemoryStream(
            Encoding.UTF8.GetBytes("some content"));

        var file = new FormFile(
            stream, 0, stream.Length, "file", "document.pdf");

        var result = await controller.ConvertPptxToPdf(file, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, fakeService.CallCount);
    }

    [Fact]
    public async Task InvalidPptx_ReturnsBadRequestAndDeletesUpload()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService, out var storagePaths);


        var uploadDirectory = storagePaths.UploadDirectory;

        var filesBefore = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var stream = new MemoryStream(
            Encoding.UTF8.GetBytes("This is not a valid PPTX archive."));

        var file = new FormFile(
            stream, 0, stream.Length, "file", "invalid.pptx");

        var result = await controller.ConvertPptxToPdf(file, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, fakeService.CallCount);

        var filesAfter = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.True(
            filesBefore.SetEquals(filesAfter),
            "The rejected upload was not deleted from uploadPPT.");
    }

    [Fact]
    public async Task ValidPptx_CallsConversionService()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "valid.pptx");

        var result = await controller.ConvertPptxToPdf(file, CancellationToken.None);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, fakeService.CallCount);

        Assert.NotNull(fakeService.LastInputPath);
        Assert.NotNull(fakeService.LastOutputPath);

        Assert.True(File.Exists(fakeService.LastInputPath));
        Assert.True(File.Exists(fakeService.LastOutputPath));

        var responseFeature = Assert.IsType<TestResponseFeature>(
            controller.HttpContext.Features.Get<IHttpResponseFeature>());

        await responseFeature.ExecuteOnCompletedAsync();

        Assert.False(File.Exists(fakeService.LastInputPath));
        Assert.False(File.Exists(fakeService.LastOutputPath));
    }

    [Fact]
    public async Task ResponseCompletion_DeletesUploadAndConvertedPdf()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "cleanup-test.pptx");

        var result = await controller.ConvertPptxToPdf(file, CancellationToken.None);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, fakeService.CallCount);

        var inputPath = fakeService.LastInputPath;
        var outputPath = fakeService.LastOutputPath;

        Assert.NotNull(inputPath);
        Assert.NotNull(outputPath);

        Assert.True(File.Exists(inputPath));
        Assert.True(File.Exists(outputPath));

        var responseFeature = Assert.IsType<TestResponseFeature>(
            controller.HttpContext.Features.Get<IHttpResponseFeature>());

        await responseFeature.ExecuteOnCompletedAsync();

        Assert.False(File.Exists(inputPath),
            "The uploaded PPTX was not deleted after response completion.");

        Assert.False(File.Exists(outputPath),
            "The converted PDF was not deleted after response completion.");
    }

    [Fact]
    public async Task ResponseCompletion_ReleasesInputAndOutputOwnership()
    {
        var fakeService = new FakeConversionService();

        var controller = CreateController(
            fakeService,
            out _,
            out var activeFileRegistry);

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "ownership-test.pptx");

        var result = await controller.ConvertPptxToPdf(
            file,
            CancellationToken.None);

        Assert.IsType<PhysicalFileResult>(result);

        Assert.NotNull(fakeService.LastInputPath);
        Assert.NotNull(fakeService.LastOutputPath);

        var inputPath = fakeService.LastInputPath;
        var outputPath = fakeService.LastOutputPath;

        // Both files must remain protected while the response is pending.
        Assert.Null(activeFileRegistry.TryClaimForCleanup(inputPath));
        Assert.Null(activeFileRegistry.TryClaimForCleanup(outputPath));

        var responseFeature = Assert.IsType<TestResponseFeature>(
            controller.HttpContext.Features.Get<IHttpResponseFeature>());

        await responseFeature.ExecuteOnCompletedAsync();

        // The response callback deletes the files and releases both leases.
        Assert.False(File.Exists(inputPath));
        Assert.False(File.Exists(outputPath));

        using var inputClaim =
            activeFileRegistry.TryClaimForCleanup(inputPath);

        using var outputClaim =
            activeFileRegistry.TryClaimForCleanup(outputPath);

        Assert.NotNull(inputClaim);
        Assert.NotNull(outputClaim);
    }
    [Fact]
    public async Task UploadWriteFailure_PropagatesAndSkipsConversion()
    {
        var fakeService = new FakeConversionService();

        var controller = CreateController(
            fakeService,
            out var storagePaths);

        // Replace the upload directory with a regular file.
        Directory.Delete(storagePaths.UploadDirectory);

        File.WriteAllText(
            storagePaths.UploadDirectory,
            "This file blocks directory creation.");

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "upload-failure.pptx");

        await Assert.ThrowsAnyAsync<IOException>(
            async () => await controller.ConvertPptxToPdf(
                file,
                CancellationToken.None));

        Assert.Equal(
            0,
            fakeService.CallCount);
    }

    [Fact]
    public async Task ConversionFailure_DeletesUploadAndReleasesOwnership()
    {
        var fakeService = new FakeConversionService
        {
            ThrowOnConversion = true
        };

        var controller = CreateController(
            fakeService,
            out var storagePaths,
            out var activeFileRegistry);

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "failure-test.pptx");

        await Assert.ThrowsAsync<IOException>(
            async () => await controller.ConvertPptxToPdf(
                file,
                CancellationToken.None));

        Assert.NotNull(fakeService.LastInputPath);

        string expectedOutputPath = Path.Combine(
            storagePaths.ConvertedDirectory,
            Path.GetFileNameWithoutExtension(fakeService.LastInputPath) + ".pdf");

        Assert.False(
            File.Exists(fakeService.LastInputPath),
            "The uploaded PPTX remained after conversion failure.");

        Assert.False(
            File.Exists(expectedOutputPath),
            "An output PDF unexpectedly remained after conversion failure.");

        using var inputClaim =
            activeFileRegistry.TryClaimForCleanup(fakeService.LastInputPath);

        using var outputClaim =
            activeFileRegistry.TryClaimForCleanup(expectedOutputPath);

        Assert.NotNull(inputClaim);
        Assert.NotNull(outputClaim);
    }

    [Fact]
    public async Task ConversionFailure_ReleasesSemaphore_ForNextRequest()
    {
        var failingService = new FakeConversionService
        {
            ThrowOnConversion = true
        };

        var failingController = CreateController(
            failingService,
            out _);

        using var firstStream = CreateValidPptx();

        var firstFile = new FormFile(
            firstStream,
            0,
            firstStream.Length,
            "file",
            "first.pptx");

        await Assert.ThrowsAsync<IOException>(
            async () => await failingController.ConvertPptxToPdf(
                firstFile,
                CancellationToken.None));

        // A second request must be able to acquire the semaphore.
        var successfulService = new FakeConversionService();

        var successfulController = CreateController(
            successfulService,
            out _);

        using var secondStream = CreateValidPptx();

        var secondFile = new FormFile(
            secondStream,
            0,
            secondStream.Length,
            "file",
            "second.pptx");

        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(3));

        var result = await successfulController.ConvertPptxToPdf(
            secondFile,
            timeout.Token);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, successfulService.CallCount);

        // Complete the response to trigger temporary-file cleanup.
        var responseFeature = Assert.IsType<TestResponseFeature>(
            successfulController.HttpContext.Features.Get<IHttpResponseFeature>());

        await responseFeature.ExecuteOnCompletedAsync();
    }

	[Fact]
    public async Task RequestCancellationDuringConversion_DeletesUploadedFile()
    {
        var fakeService = new FakeConversionService
        {
            BlockUntilCancelled = true
        };

        var controller = CreateController(
        fakeService,
        out var storagePaths,
        out var activeFileRegistry);

        var uploadDirectory = storagePaths.UploadDirectory;

        var filesBefore = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "cancel-test.pptx");

        using var cancellationSource = new CancellationTokenSource();

        var conversionTask = controller.ConvertPptxToPdf(
            file,
            cancellationSource.Token
        );

        await fakeService.ConversionStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5));

        Assert.NotNull(fakeService.LastInputPath);
        Assert.True(File.Exists(fakeService.LastInputPath));

        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await conversionTask);

        Assert.False(
            File.Exists(fakeService.LastInputPath),
            "The uploaded PPTX was not deleted after request cancellation.");

        var filesAfter = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.True(
            filesBefore.SetEquals(filesAfter),
            "Unexpected files remained in uploadPPT after cancellation.");

        Assert.Equal(1, fakeService.CallCount);
	    var expectedOutputPath = Path.Combine(
        storagePaths.ConvertedDirectory,
        Path.GetFileNameWithoutExtension(fakeService.LastInputPath!) + ".pdf");

	    using var inputClaim =
    	    activeFileRegistry.TryClaimForCleanup(fakeService.LastInputPath!);

	    using var outputClaim =
    	    activeFileRegistry.TryClaimForCleanup(expectedOutputPath);

	    Assert.NotNull(inputClaim);
	    Assert.NotNull(outputClaim);

    }

    [Fact]
    public async Task ValidDocx_CallsConversionService_AndCleansFiles()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = CreateValidDocx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "valid.docx");

        var result = await controller.ConvertDocxToPdf(
            file, CancellationToken.None);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, fakeService.CallCount);

        Assert.NotNull(fakeService.LastInputPath);
        Assert.NotNull(fakeService.LastOutputPath);

        Assert.True(File.Exists(fakeService.LastInputPath));
        Assert.True(File.Exists(fakeService.LastOutputPath));

        var responseFeature = Assert.IsType<TestResponseFeature>(
            controller.HttpContext.Features.Get<IHttpResponseFeature>());

        await responseFeature.ExecuteOnCompletedAsync();

        Assert.False(File.Exists(fakeService.LastInputPath));
        Assert.False(File.Exists(fakeService.LastOutputPath));
    }

    [Fact]
    public async Task ValidDoc_CallsConversionService()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = CreateValidDoc();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "valid.doc");

        var result = await controller.ConvertDocxToPdf(
            file, CancellationToken.None);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, fakeService.CallCount);

        Assert.NotNull(fakeService.LastInputPath);
        Assert.True(File.Exists(fakeService.LastInputPath));

        var responseFeature = Assert.IsType<TestResponseFeature>(
            controller.HttpContext.Features.Get<IHttpResponseFeature>());

        await responseFeature.ExecuteOnCompletedAsync();

        Assert.False(File.Exists(fakeService.LastInputPath));
        Assert.False(File.Exists(fakeService.LastOutputPath!));
    }

    [Fact]
    public async Task InvalidDocx_ReturnsBadRequestAndSkipsConversion()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService, out var storagePaths);

        var filesBefore = Directory.GetFiles(
                storagePaths.DocumentUploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var stream = new MemoryStream(
            Encoding.UTF8.GetBytes("Not a valid DOCX file"));

        var file = new FormFile(
            stream, 0, stream.Length, "file", "invalid.docx");

        var result = await controller.ConvertDocxToPdf(
            file, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, fakeService.CallCount);

        var filesAfter = Directory.GetFiles(
                storagePaths.DocumentUploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.True(filesBefore.SetEquals(filesAfter));
    }
    [Fact]
    public async Task UnsupportedDocumentExtension_ReturnsBadRequest()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = new MemoryStream(
            Encoding.UTF8.GetBytes("some content"));

        var file = new FormFile(
            stream, 0, stream.Length, "file", "document.pdf");

        var result = await controller.ConvertDocxToPdf(
            file, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, fakeService.CallCount);
    }

    [Fact]
    public async Task EmptyDocumentUpload_ReturnsBadRequest()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = new MemoryStream();

        var file = new FormFile(
            stream, 0, 0, "file", "empty.docx");

        var result = await controller.ConvertDocxToPdf(
            file, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, fakeService.CallCount);
    }

    [Fact]
    public async Task DocumentConversionFailure_DeletesUploadAndReleasesOwnership()
    {
        var fakeService = new FakeConversionService
        {
            ThrowOnConversion = true
        };

        var controller = CreateController(
            fakeService,
            out var storagePaths,
            out var activeFileRegistry);

        using var stream = CreateValidDocx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "failure.docx");

        await Assert.ThrowsAsync<IOException>(
            async () => await controller.ConvertDocxToPdf(
                file, CancellationToken.None));

        Assert.NotNull(fakeService.LastInputPath);

        string expectedOutputPath = Path.Combine(
            storagePaths.ConvertedDirectory,
            Path.GetFileNameWithoutExtension(
                fakeService.LastInputPath) + ".pdf");

        Assert.False(File.Exists(fakeService.LastInputPath));
        Assert.False(File.Exists(expectedOutputPath));

        using var inputClaim =
            activeFileRegistry.TryClaimForCleanup(
                fakeService.LastInputPath);

        using var outputClaim =
            activeFileRegistry.TryClaimForCleanup(expectedOutputPath);

        Assert.NotNull(inputClaim);
        Assert.NotNull(outputClaim);
    }

    [Fact]
    public async Task DocumentCancellation_DeletesUploadAndReleasesOwnership()
    {
        var fakeService = new FakeConversionService
        {
            BlockUntilCancelled = true
        };

        var controller = CreateController(
            fakeService,
            out var storagePaths,
            out var activeFileRegistry);

        using var stream = CreateValidDocx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "cancel.docx");

        using var cancellationSource = new CancellationTokenSource();

        var conversionTask = controller.ConvertDocxToPdf(
            file, cancellationSource.Token);

        await fakeService.ConversionStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5));

        Assert.NotNull(fakeService.LastInputPath);
        Assert.True(File.Exists(fakeService.LastInputPath));

        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await conversionTask);

        Assert.False(File.Exists(fakeService.LastInputPath));

        string expectedOutputPath = Path.Combine(
            storagePaths.ConvertedDirectory,
            Path.GetFileNameWithoutExtension(
                fakeService.LastInputPath) + ".pdf");

        using var inputClaim =
            activeFileRegistry.TryClaimForCleanup(
                fakeService.LastInputPath);

        using var outputClaim =
            activeFileRegistry.TryClaimForCleanup(expectedOutputPath);

        Assert.NotNull(inputClaim);
        Assert.NotNull(outputClaim);
    }

    [Fact]
    public async Task OversizedPptx_ReturnsPayloadTooLargeAndSkipsConversion()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(
            fakeService,
            out var storagePaths);

        var uploadDirectory = storagePaths.UploadDirectory;
        var filesBefore = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("small-buffer"));

        var file = new FormFile(
            stream,
            0,
            UploadLimitsOptions.DefaultMaxFileSizeBytes + 1,
            "file",
            "oversized.pptx");

        var result = await controller.ConvertPptxToPdf(file, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, problem.Status);
        Assert.Equal(0, fakeService.CallCount);

        var filesAfter = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(filesBefore.SetEquals(filesAfter));
    }

    [Fact]
    public async Task OversizedDocx_ReturnsPayloadTooLargeAndSkipsConversion()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(
            fakeService,
            out var storagePaths);

        var uploadDirectory = storagePaths.DocumentUploadDirectory;
        var filesBefore = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("small-buffer"));

        var file = new FormFile(
            stream,
            0,
            UploadLimitsOptions.DefaultMaxFileSizeBytes + 1,
            "file",
            "oversized.docx");

        var result = await controller.ConvertDocxToPdf(file, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, problem.Status);
        Assert.Equal(0, fakeService.CallCount);

        var filesAfter = Directory.GetFiles(uploadDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(filesBefore.SetEquals(filesAfter));
    }

    [Fact]
    public async Task ExactLimitPptx_IsNotRejectedBySizeCheck()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream,
            0,
            UploadLimitsOptions.DefaultMaxFileSizeBytes,
            "file",
            "exact-limit.pptx");

        var result = await controller.ConvertPptxToPdf(file, CancellationToken.None);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, fakeService.CallCount);

        var responseFeature = Assert.IsType<TestResponseFeature>(
            controller.HttpContext.Features.Get<IHttpResponseFeature>());
        await responseFeature.ExecuteOnCompletedAsync();
    }

    [Fact]
    public async Task ExactLimitDocx_IsNotRejectedBySizeCheck()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = CreateValidDocx();

        var file = new FormFile(
            stream,
            0,
            UploadLimitsOptions.DefaultMaxFileSizeBytes,
            "file",
            "exact-limit.docx");

        var result = await controller.ConvertDocxToPdf(file, CancellationToken.None);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, fakeService.CallCount);

        var responseFeature = Assert.IsType<TestResponseFeature>(
            controller.HttpContext.Features.Get<IHttpResponseFeature>());
        await responseFeature.ExecuteOnCompletedAsync();
    }

    private  PDFStudioController CreateController(
        FakeConversionService fakeService)
    {
        return CreateController(fakeService, out _, out _);
    }

    private  PDFStudioController CreateController(
        FakeConversionService fakeService,
        out StoragePaths storagePaths)
    {
        return CreateController(fakeService, out storagePaths, out _);
    }

    private  PDFStudioController CreateController(
        FakeConversionService fakeService,
        out StoragePaths storagePaths,
        out ActiveFileRegistry activeFileRegistry)
    {
        // string rootDirectory = Path.Combine(
        //     Path.GetTempPath(),
        //     $"PDFStudioControllerTests_{Guid.NewGuid():N}");
        //
        // Directory.CreateDirectory(rootDirectory);

        var storageOptions = new StorageOptions();

        storagePaths = new StoragePaths(
            storageOptions,
            _rootDirectory);

        storagePaths.EnsureDirectoriesExist();

        activeFileRegistry = new ActiveFileRegistry();

        fakeService.OutputDirectory = storagePaths.ConvertedDirectory;

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<PresentationFileValidator>();
        services.AddSingleton<DocumentFileValidator>();
        services.AddSingleton<IConversionService>(fakeService);
        services.AddSingleton(storagePaths);
        services.AddSingleton(activeFileRegistry);
        services.AddSingleton(new UploadLimitsOptions());

        var provider = services.BuildServiceProvider();

        var httpContext = new DefaultHttpContext();

        httpContext.Features.Set<IHttpResponseFeature>(
            new TestResponseFeature());

        var controller = ActivatorUtilities.CreateInstance<PDFStudioController>(
            provider);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };

        return controller;
    }

    private static MemoryStream CreateValidPptx()
    {
        var stream = new MemoryStream();

        using (var archive = new ZipArchive(
            stream,
            ZipArchiveMode.Create,
            true))
        {
            AddEntry(
                archive,
                "[Content_Types].xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                    <Default Extension="xml" ContentType="application/xml"/>
                </Types>
                """);

            AddEntry(
                archive,
                "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                    <Relationship Id="rId1"
                        Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"
                        Target="ppt/presentation.xml"/>
                </Relationships>
                """);

            AddEntry(
                archive,
                "ppt/presentation.xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <presentation xmlns="http://schemas.openxmlformats.org/presentationml/2006/main"
                    xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                </presentation>
                """);

            AddEntry(
                archive,
                "ppt/_rels/presentation.xml.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                </Relationships>
                """);
        }

        stream.Position = 0;
        return stream;
    }

    private static MemoryStream CreateValidDocx()
    {
        var stream = new MemoryStream();

        using (var archive = new ZipArchive(
                   stream,
                   ZipArchiveMode.Create,
                   true))
        {
            AddEntry(
                archive,
                "[Content_Types].xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                    <Default Extension="xml" ContentType="application/xml"/>
                    <Override PartName="/word/document.xml"
                        ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                </Types>
                """);

            AddEntry(
                archive,
                "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                    <Relationship Id="rId1"
                        Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"
                        Target="word/document.xml"/>
                </Relationships>
                """);

            AddEntry(
                archive,
                "word/document.xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                    <w:body>
                        <w:p>
                            <w:r>
                                <w:t>Hello DOCX</w:t>
                            </w:r>
                        </w:p>
                        <w:sectPr/>
                    </w:body>
                </w:document>
                """);
        }

        stream.Position = 0;
        return stream;
    }

    private static MemoryStream CreateValidDoc()
    {
        byte[] oleHeader =
        [
            0xD0, 0xCF, 0x11, 0xE0,
            0xA1, 0xB1, 0x1A, 0xE1
        ];

        return new MemoryStream(oleHeader);
    }

    private static void AddEntry(
        ZipArchive archive,
        string name,
        string content)
    {
        var entry = archive.CreateEntry(name);

        using var entryStream = entry.Open();
        using var writer = new StreamWriter(entryStream);

        writer.Write(content);
    }

    private sealed class FakeConversionService : IConversionService
    {
        public bool ThrowOnConversion { get; set; }

        public int CallCount { get; private set; }

        public string? LastInputPath { get; private set; }

        public string? LastOutputPath { get; private set; }

        public string OutputDirectory { get; set; } = string.Empty;

		public bool BlockUntilCancelled { get; set; }

		public CancellationToken LastCancellationToken { get; private set; }

		public TaskCompletionSource<bool> ConversionStarted { get; } =
    				new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> ConvertPptxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            CallCount++;

            LastInputPath = inputPath;
            LastCancellationToken = cancellationToken;

            ConversionStarted.TrySetResult(true);

            if (ThrowOnConversion)
            {
                throw new IOException("Simulated conversion failure.");
            }


            if (BlockUntilCancelled)
            {
                await Task.Delay(
                    Timeout.InfiniteTimeSpan,
                    cancellationToken
                );
            }

            var outputDirectory = OutputDirectory;

            Directory.CreateDirectory(outputDirectory);

            LastOutputPath = Path.Combine(
            outputDirectory,
            Path.GetFileNameWithoutExtension(inputPath) + ".pdf");

            await File.WriteAllBytesAsync(
                LastOutputPath,
                Encoding.UTF8.GetBytes("%PDF-1.7\nFake PDF content"),
                cancellationToken
            );

            return LastOutputPath;
        }
        public Task<string> ConvertDocxToPdfAsync(
            string inputPath,
            CancellationToken cancellationToken)
        {
            return ConvertPptxToPdfAsync(
                inputPath,
                cancellationToken);
        }
    }

    private sealed class TestResponseFeature : IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)>
            _onCompleted = [];

        public int StatusCode { get; set; } = 200;

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } =
            new HeaderDictionary();

        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted { get; set; }

        public void OnStarting(Func<object, Task> callback, object state)
        {
        }

        public void OnCompleted(Func<object, Task> callback, object state)
        {
            _onCompleted.Add((callback, state));
        }

        public async Task ExecuteOnCompletedAsync()
        {
            foreach (var registration in _onCompleted.AsEnumerable().Reverse())
            {
                await registration.Callback(registration.State);
            }
        }
    }
}

[CollectionDefinition("Controller tests", DisableParallelization = true)]
public sealed class ControllerTestCollection;