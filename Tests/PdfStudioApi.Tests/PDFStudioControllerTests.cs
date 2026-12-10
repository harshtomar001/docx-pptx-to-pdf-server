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


[Collection("Controller tests")]
public sealed class PDFStudioControllerTests
{
    [Fact]
    public async Task EmptyUpload_ReturnsBadRequest()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = new MemoryStream();

        var file = new FormFile(stream, 0, 0, "file", "empty.pptx");

        var result = await controller.ConvertPptxToPdf(file);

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

        var result = await controller.ConvertPptxToPdf(file);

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

        var result = await controller.ConvertPptxToPdf(file);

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

        var result = await controller.ConvertPptxToPdf(file);

        Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(1, fakeService.CallCount);

        Assert.NotNull(fakeService.LastInputPath);
        Assert.NotNull(fakeService.LastOutputPath);

        Assert.True(File.Exists(fakeService.LastInputPath));
        Assert.True(File.Exists(fakeService.LastOutputPath));
    }

    [Fact]
    public async Task ResponseCompletion_DeletesUploadAndConvertedPdf()
    {
        var fakeService = new FakeConversionService();
        var controller = CreateController(fakeService);

        using var stream = CreateValidPptx();

        var file = new FormFile(
            stream, 0, stream.Length, "file", "cleanup-test.pptx");

        var result = await controller.ConvertPptxToPdf(file);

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

    private static PDFStudioController CreateController(
        FakeConversionService fakeService)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<PresentationFileValidator>();
        services.AddSingleton<IConversionService>(fakeService);
        var storageOptions = new StorageOptions();

        var storagePaths = new StoragePaths(
            storageOptions,
            Directory.GetCurrentDirectory()
        );

        storagePaths.EnsureDirectoriesExist();

        fakeService.OutputDirectory = storagePaths.ConvertedDirectory;
        services.AddSingleton(storagePaths);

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

    private static PDFStudioController CreateController(
        FakeConversionService fakeService,
        out StoragePaths storagePaths)
    {
        var storageOptions = new StorageOptions();

        storagePaths = new StoragePaths(
            storageOptions,
            Directory.GetCurrentDirectory()
        );

        storagePaths.EnsureDirectoriesExist();

        fakeService.OutputDirectory = storagePaths.ConvertedDirectory;

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<PresentationFileValidator>();
        services.AddSingleton<IConversionService>(fakeService);
        services.AddSingleton(storagePaths);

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
        public int CallCount { get; private set; }

        public string? LastInputPath { get; private set; }

        public string? LastOutputPath { get; private set; }

        public string OutputDirectory { get; set; } = string.Empty;

        public Task<string> ConvertPptxToPdfAsync(string inputPath)
        {
            CallCount++;

            LastInputPath = inputPath;

            var outputDirectory = OutputDirectory;

            Directory.CreateDirectory(outputDirectory);

            LastOutputPath = Path.Combine(
                outputDirectory,
                $"test-{Guid.NewGuid():N}.pdf");

            File.WriteAllBytes(
                LastOutputPath,
                Encoding.UTF8.GetBytes("%PDF-1.7\nFake PDF content"));

            return Task.FromResult(LastOutputPath);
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