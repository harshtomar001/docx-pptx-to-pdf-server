namespace PdfStudioApi.Configuration;

public sealed class ConversionTimeoutOptions
{
    public const string SectionName = "ConversionTimeout";

    public const double DefaultRequestDeadlineSeconds = 180.0;

    public double RequestDeadlineSeconds { get; set; } = DefaultRequestDeadlineSeconds;

    public void Validate()
    {
        if (double.IsNaN(RequestDeadlineSeconds) ||
            double.IsInfinity(RequestDeadlineSeconds) ||
            RequestDeadlineSeconds <= 0)
        {
            throw new InvalidOperationException(
                "ConversionTimeout:RequestDeadlineSeconds must be a finite number greater than zero.");
        }
    }
}
