namespace PdfStudioApi.Validation;

public sealed record DocumentValidationOptions
{
    public int MaxZipEntries { get; init; } = 10_000;

    public long MaxExpandedSize { get; init; } =
        512L * 1024 * 1024;

    public long MaxXmlSize { get; init; } =
        16L * 1024 * 1024;

    public int BufferSize { get; init; } = 81920;
}