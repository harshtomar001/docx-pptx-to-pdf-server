namespace PdfStudioApi.Configuration;

public sealed class ConcurrencyOptions
{
    public const string SectionName = "Concurrency";

    public int PermitLimit { get; set; } = 1;

    public int QueueLimit { get; set; } = 2;

    public void Validate()
    {
        if (PermitLimit <= 0)
        {
            throw new InvalidOperationException(
                "Concurrency:PermitLimit must be greater than zero.");
        }

        if (QueueLimit < 0)
        {
            throw new InvalidOperationException(
                "Concurrency:QueueLimit cannot be negative.");
        }
    }
}