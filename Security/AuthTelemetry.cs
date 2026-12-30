using System.Diagnostics.Metrics;

namespace PdfStudioApi.Security;

public sealed class AuthTelemetry : IDisposable
{
    public const string ModeFirebaseJwt = "firebase_jwt";
    public const string ModeLegacyDeviceId = "legacy_device_id";
    public const string ModeRejected = "authentication_rejected";

    private readonly Meter _meter = new("PdfStudioApi.Auth");
    private readonly Counter<long> _outcomeCounter;
    private readonly ILogger<AuthTelemetry> _logger;

    private long _firebaseJwtCount;
    private long _legacyDeviceIdCount;
    private long _rejectedCount;

    public AuthTelemetry(ILogger<AuthTelemetry> logger)
    {
        _logger = logger;
        _outcomeCounter = _meter.CreateCounter<long>(
            "pdfstudio.auth.outcomes",
            description: "Aggregate authentication outcomes for conversion endpoints.");
    }

    public long FirebaseJwtCount => Interlocked.Read(ref _firebaseJwtCount);
    public long LegacyDeviceIdCount => Interlocked.Read(ref _legacyDeviceIdCount);
    public long RejectedCount => Interlocked.Read(ref _rejectedCount);

    public void RecordFirebaseJwt(string path)
    {
        Interlocked.Increment(ref _firebaseJwtCount);
        _outcomeCounter.Add(1, new KeyValuePair<string, object?>("auth_mode", ModeFirebaseJwt));
        _logger.LogInformation(
            "Conversion authentication outcome: {AuthMode}, Path: {Path}",
            ModeFirebaseJwt,
            path);
    }

    public void RecordLegacyDeviceId(string path)
    {
        Interlocked.Increment(ref _legacyDeviceIdCount);
        _outcomeCounter.Add(1, new KeyValuePair<string, object?>("auth_mode", ModeLegacyDeviceId));
        _logger.LogInformation(
            "Conversion authentication outcome: {AuthMode}, Path: {Path}",
            ModeLegacyDeviceId,
            path);
    }

    public void RecordRejected(string path, string reason)
    {
        Interlocked.Increment(ref _rejectedCount);
        _outcomeCounter.Add(
            1,
            new KeyValuePair<string, object?>("auth_mode", ModeRejected),
            new KeyValuePair<string, object?>("reason", reason));
        _logger.LogWarning(
            "Conversion authentication outcome: {AuthMode}, Reason: {Reason}, Path: {Path}",
            ModeRejected,
            reason,
            path);
    }

    public void Dispose()
    {
        _meter.Dispose();
    }
}
