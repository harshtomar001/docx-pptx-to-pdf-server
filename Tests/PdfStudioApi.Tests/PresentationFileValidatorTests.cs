using System.IO.Compression;
using System.Text;
using PdfStudioApi.Validation;
using Xunit;

namespace PdfStudioApi.Tests;

public class PresentationFileValidatorTests
{
    private const string ContentTypesNamespace =
        "http://schemas.openxmlformats.org/package/2006/content-types";

    private const string RelationshipsNamespace =
        "http://schemas.openxmlformats.org/package/2006/relationships";

    private const string PresentationNamespace =
        "http://schemas.openxmlformats.org/presentationml/2006/main";

    private static readonly byte[] OleSignature =
    {
        0xD0, 0xCF, 0x11, 0xE0,
        0xA1, 0xB1, 0x1A, 0xE1
    };

    [Fact]
    public void Validate_ValidPptx_ReturnsValid()
    {
        using var file = CreatePptx();

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pptx");

        Assert.True(result.IsValid, result.ErrorMessage);
    }

    [Fact]
    public void Validate_ValidOleSignature_ReturnsValid()
    {
        using var file = CreateFile(OleSignature);

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".ppt");

        Assert.True(result.IsValid, result.ErrorMessage);
    }

    [Fact]
    public void Validate_RandomZip_ReturnsInvalid()
    {
        using var memoryStream = new MemoryStream();

        using (var archive = new ZipArchive(
                   memoryStream,
                   ZipArchiveMode.Create,
                   true))
        {
            AddEntry(archive, "hello.txt", "Hello world");
        }

        using var file = CreateFile(memoryStream.ToArray());

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_CorruptedArchive_ReturnsInvalid()
    {
        using var file = CreateFile(
            Encoding.UTF8.GetBytes("This is not a ZIP archive")
        );

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_MissingRequiredComponent_ReturnsInvalid()
    {
        using var file = CreatePptx(includePresentation: false);

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_MalformedXml_ReturnsInvalid()
    {
        using var file = CreatePptx(
            presentationXml: "<presentation>"
        );

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_IncorrectRootElement_ReturnsInvalid()
    {
        using var file = CreatePptx(
            presentationXml: $"<wrongRoot xmlns=\"{PresentationNamespace}\" />"
        );

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_IncorrectNamespace_ReturnsInvalid()
    {
        using var file = CreatePptx(
            presentationXml: "<presentation xmlns=\"wrong-namespace\" />"
        );

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_TooManyEntries_ReturnsInvalid()
    {
        using var file = CreatePptx(
            additionalEntries: 5
        );

        var options = new PresentationValidationOptions
        {
            MaxZipEntries = 4
        };

        var validator = new PresentationFileValidator(options);

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_ExpandedSizeExceeded_ReturnsInvalid()
    {
        using var file = CreatePptx(
            additionalContent: new string('A', 4096)
        );

        var options = new PresentationValidationOptions
        {
            MaxExpandedSize = 1024
        };

        var validator = new PresentationFileValidator(options);

        var result = validator.Validate(file.Path, ".pptx");

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_UnsupportedExtension_ReturnsInvalid()
    {
        using var file = CreatePptx();

        var validator = new PresentationFileValidator();

        var result = validator.Validate(file.Path, ".pdf");

        Assert.False(result.IsValid);
    }

    private static TempFile CreatePptx(
        bool includePresentation = true,
        string? presentationXml = null,
        int additionalEntries = 0,
        string? additionalContent = null)
    {
        using var memoryStream = new MemoryStream();

        using (var archive = new ZipArchive(
            memoryStream,
            ZipArchiveMode.Create,
            true))
        {
            AddEntry(
                archive,
                "[Content_Types].xml",
                $"<Types xmlns=\"{ContentTypesNamespace}\" />"
            );

            AddEntry(
                archive,
                "_rels/.rels",
                $"<Relationships xmlns=\"{RelationshipsNamespace}\" />"
            );

            if (includePresentation)
            {
                AddEntry(
                    archive,
                    "ppt/presentation.xml",
                    presentationXml ??
                    $"<presentation xmlns=\"{PresentationNamespace}\" />"
                );
            }

            AddEntry(
                archive,
                "ppt/_rels/presentation.xml.rels",
                $"<Relationships xmlns=\"{RelationshipsNamespace}\" />"
            );

            for (int i = 0; i < additionalEntries; i++)
            {
                AddEntry(
                    archive,
                    $"extra/file{i}.txt",
                    "test"
                );
            }

            if (additionalContent != null)
            {
                AddEntry(
                    archive,
                    "extra/content.txt",
                    additionalContent
                );
            }
        }

        return CreateFile(memoryStream.ToArray());
    }

    private static void AddEntry(
        ZipArchive archive,
        string name,
        string content)
    {
        var entry = archive.CreateEntry(name);

        using var stream = entry.Open();

        byte[] bytes = Encoding.UTF8.GetBytes(content);

        stream.Write(bytes, 0, bytes.Length);
    }

    private static TempFile CreateFile(byte[] content)
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"{Guid.NewGuid():N}.tmp"
        );

        File.WriteAllBytes(path, content);

        return new TempFile(path);
    }

    private sealed class TempFile : IDisposable
    {
        public string Path { get; }

        public TempFile(string path)
        {
            Path = path;
        }

        public void Dispose()
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }
}