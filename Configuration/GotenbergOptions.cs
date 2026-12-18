namespace PdfStudioApi.Configuration;

public sealed class GotenbergOptions
{
    public const string SectionName = "Gotenberg";

    public string BaseUrl { get; set; } = string.Empty;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            throw new InvalidOperationException(
                "Gotenberg:BaseUrl configuration is required.");
        }

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(
                "Gotenberg:BaseUrl must be an absolute URL.");
        }

        if (uri.Scheme != Uri.UriSchemeHttp &&
            uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                "Gotenberg:BaseUrl must use HTTP or HTTPS.");
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException(
                "Gotenberg:BaseUrl must contain a valid host.");
        }
    }
}