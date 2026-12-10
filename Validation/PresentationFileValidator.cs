using System.IO.Compression;
using System.Xml;

namespace PdfStudioApi.Validation;

public sealed record PresentationValidationResult(
    bool IsValid,
    string? ErrorMessage
);

public sealed class PresentationFileValidator
{
    private readonly PresentationValidationOptions _options;

    private static readonly byte[] OleSignature =
    {
        0xD0, 0xCF, 0x11, 0xE0,
        0xA1, 0xB1, 0x1A, 0xE1
    };

    public PresentationFileValidator(
        PresentationValidationOptions? options = null)
    {
        _options = options ?? new PresentationValidationOptions();

        if (_options.MaxZipEntries <= 0 ||
            _options.MaxExpandedSize <= 0 ||
            _options.MaxXmlSize <= 0 ||
            _options.BufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "All validation limits must be greater than zero."
            );
        }
    }

    public PresentationValidationResult Validate(
        string filePath,
        string extension)
    {
        if (!File.Exists(filePath))
        {
            return Invalid("Uploaded file could not be found.");
        }

        extension = extension.ToLowerInvariant();

        try
        {
            return extension switch
            {
                ".pptx" => ValidatePptx(filePath),
                ".ppt" => ValidatePpt(filePath),
                _ => Invalid("Only PPT and PPTX files are supported.")
            };
        }
        catch (InvalidDataException)
        {
            return Invalid("The uploaded file is not a valid presentation.");
        }
        catch (XmlException)
        {
            return Invalid("The presentation contains invalid XML.");
        }
        catch (IOException)
        {
            return Invalid("The uploaded file could not be read.");
        }
    }

    private PresentationValidationResult ValidatePptx(
        string filePath)
    {
        using var fileStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
        );

        using var archive = new ZipArchive(
            fileStream,
            ZipArchiveMode.Read
        );

        if (archive.Entries.Count > _options.MaxZipEntries)
        {
            return Invalid(
                "The presentation contains too many archive entries."
            );
        }

        long declaredExpandedSize = 0;

        foreach (var entry in archive.Entries)
        {
            if (entry.Length > _options.MaxExpandedSize ||
                declaredExpandedSize >
                _options.MaxExpandedSize - entry.Length)
            {
                return Invalid(
                    "The presentation exceeds the allowed expanded size."
                );
            }

            declaredExpandedSize += entry.Length;
        }

        var sizeValidation = ValidateActualExpandedSize(archive);

        if (!sizeValidation.IsValid)
        {
            return sizeValidation;
        }

        var requiredFiles = new Dictionary<
            string,
            (string Namespace, string RootElement)>
        {
            ["[Content_Types].xml"] = (
                "http://schemas.openxmlformats.org/package/2006/content-types",
                "Types"
            ),

            ["_rels/.rels"] = (
                "http://schemas.openxmlformats.org/package/2006/relationships",
                "Relationships"
            ),

            ["ppt/presentation.xml"] = (
                "http://schemas.openxmlformats.org/presentationml/2006/main",
                "presentation"
            ),

            ["ppt/_rels/presentation.xml.rels"] = (
                "http://schemas.openxmlformats.org/package/2006/relationships",
                "Relationships"
            )
        };

        foreach (var requiredFile in requiredFiles)
        {
            var entry = archive.GetEntry(requiredFile.Key);

            if (entry == null)
            {
                return Invalid(
                    $"The presentation is missing a required component: {requiredFile.Key}"
                );
            }

            if (entry.Length > _options.MaxXmlSize)
            {
                return Invalid(
                    "A required presentation XML file is too large."
                );
            }

            var xmlResult = ValidateXml(
                entry,
                requiredFile.Value.Namespace,
                requiredFile.Value.RootElement
            );

            if (!xmlResult.IsValid)
            {
                return xmlResult;
            }
        }

        return Valid();
    }

    private PresentationValidationResult ValidateActualExpandedSize(
        ZipArchive archive)
    {
        byte[] buffer = new byte[_options.BufferSize];

        long totalExpandedSize = 0;

        foreach (var entry in archive.Entries)
        {
            using var entryStream = entry.Open();

            int bytesRead;

            while ((bytesRead = entryStream.Read(
                buffer,
                0,
                buffer.Length
            )) > 0)
            {
                if (totalExpandedSize >
                    _options.MaxExpandedSize - bytesRead)
                {
                    return Invalid(
                        "The presentation exceeds the allowed expanded size."
                    );
                }

                totalExpandedSize += bytesRead;
            }
        }

        return Valid();
    }

    private static PresentationValidationResult ValidatePpt(
        string filePath)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
        );

        if (stream.Length < OleSignature.Length)
        {
            return Invalid("The uploaded PPT file is too small.");
        }

        byte[] signature = new byte[OleSignature.Length];

        int bytesRead = stream.Read(
            signature,
            0,
            signature.Length
        );

        if (bytesRead != OleSignature.Length ||
            !signature.SequenceEqual(OleSignature))
        {
            return Invalid(
                "The uploaded file does not have a valid OLE container signature."
            );
        }

        return Valid();
    }

    private PresentationValidationResult ValidateXml(
        ZipArchiveEntry entry,
        string expectedNamespace,
        string expectedRootElement)
    {
        using var stream = entry.Open();

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = _options.MaxXmlSize
        };

        using var reader = XmlReader.Create(stream, settings);

        if (reader.MoveToContent() != XmlNodeType.Element)
        {
            return Invalid(
                $"An invalid XML structure was found in {entry.FullName}."
            );
        }

        if (reader.LocalName != expectedRootElement ||
            reader.NamespaceURI != expectedNamespace)
        {
            return Invalid(
                $"An invalid XML structure was found in {entry.FullName}."
            );
        }

        while (reader.Read())
        {
        }

        return Valid();
    }

    private static PresentationValidationResult Valid()
    {
        return new PresentationValidationResult(true, null);
    }

    private static PresentationValidationResult Invalid(string message)
    {
        return new PresentationValidationResult(false, message);
    }
}