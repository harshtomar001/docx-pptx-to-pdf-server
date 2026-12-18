using System.IO.Compression;
using System.Xml;

namespace PdfStudioApi.Validation;

public sealed record DocumentValidationResult(
    bool IsValid,
    string? ErrorMessage
);

public sealed class DocumentFileValidator
{
    private readonly DocumentValidationOptions _options;

    private static readonly byte[] OleSignature =
    {
        0xD0, 0xCF, 0x11, 0xE0,
        0xA1, 0xB1, 0x1A, 0xE1
    };

    private const string ContentTypesNamespace =
        "http://schemas.openxmlformats.org/package/2006/content-types";

    private const string RelationshipsNamespace =
        "http://schemas.openxmlformats.org/package/2006/relationships";

    private const string WordNamespace =
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public DocumentFileValidator(
        DocumentValidationOptions? options = null)
    {
        _options = options ?? new DocumentValidationOptions();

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

    public DocumentValidationResult Validate(
        string filePath,
        string extension)
    {
        if (!File.Exists(filePath))
        {
            return Invalid("Uploaded document could not be found.");
        }

        extension = extension.ToLowerInvariant();

        try
        {
            return extension switch
            {
                ".docx" => ValidateDocx(filePath),
                ".doc" => ValidateDoc(filePath),
                _ => Invalid("Only DOC and DOCX files are supported.")
            };
        }
        catch (InvalidDataException)
        {
            return Invalid("The uploaded file is not a valid document.");
        }
        catch (XmlException)
        {
            return Invalid("The document contains invalid XML.");
        }
        catch (IOException)
        {
            return Invalid("The uploaded document could not be read.");
        }
    }

    private DocumentValidationResult ValidateDocx(string filePath)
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
                "The document contains too many archive entries."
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
                    "The document exceeds the allowed expanded size."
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
                ContentTypesNamespace,
                "Types"
            ),

            ["_rels/.rels"] = (
                RelationshipsNamespace,
                "Relationships"
            ),

            ["word/document.xml"] = (
                WordNamespace,
                "document"
            )
        };

        foreach (var requiredFile in requiredFiles)
        {
            var entry = archive.GetEntry(requiredFile.Key);

            if (entry == null)
            {
                return Invalid(
                    $"The document is missing a required component: {requiredFile.Key}"
                );
            }

            if (entry.Length > _options.MaxXmlSize)
            {
                return Invalid(
                    "A required document XML file is too large."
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

    private DocumentValidationResult ValidateActualExpandedSize(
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
                        "The document exceeds the allowed expanded size."
                    );
                }

                totalExpandedSize += bytesRead;
            }
        }

        return Valid();
    }

    private static DocumentValidationResult ValidateDoc(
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
            return Invalid("The uploaded DOC file is too small.");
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

    private DocumentValidationResult ValidateXml(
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

    private static DocumentValidationResult Valid()
    {
        return new DocumentValidationResult(true, null);
    }

    private static DocumentValidationResult Invalid(string message)
    {
        return new DocumentValidationResult(false, message);
    }
}