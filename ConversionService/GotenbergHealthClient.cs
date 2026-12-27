namespace PdfStudioApi.ConversionService;

public sealed class GotenbergHealthClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<GotenbergHealthClient> _logger;

    public GotenbergHealthClient(
        HttpClient httpClient,
        ILogger<GotenbergHealthClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(2.5));

        try
        {
            using var response = await _httpClient.GetAsync("/health", timeoutCts.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Gotenberg readiness check failed.");
            return false;
        }
    }
}
