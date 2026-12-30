using System.Globalization;

namespace PdfStudioApi.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";
    public const string DefaultFirebaseProjectId = "pdfstudio-e6658";
    public const int MaximumLegacyMigrationDays = 30;

    public string FirebaseProjectId { get; init; } = DefaultFirebaseProjectId;
    public string? MetadataAddress { get; init; }
    public bool AllowLegacyDeviceIdFallback { get; init; }

    public string? LegacyFallbackStartedAtUtc { get; init; }
    public string? LegacyFallbackCutoffUtc { get; init; }

    public int AuthenticatedPermitLimitPerMinute { get; init; } = 5;
    public int LegacyDevicePermitLimitPerMinute { get; init; } = 2;
    public int LegacyGlobalPermitLimitPerMinute { get; init; } = 10;
    public int PreAuthIpPermitLimitPerMinute { get; init; } = 30;

    public string ExpectedIssuer => $"https://securetoken.google.com/{FirebaseProjectId}";
    public string ExpectedAudience => FirebaseProjectId;

    public static AuthOptions Load(IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection(SectionName);

        string projectId = section["FirebaseProjectId"]?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            projectId = DefaultFirebaseProjectId;
        }

        string? metadataAddress = section["MetadataAddress"]?.Trim();
        if (string.IsNullOrWhiteSpace(metadataAddress))
        {
            metadataAddress = null;
        }

        string? rawAllowLegacy = section["AllowLegacyDeviceIdFallback"];
        bool allowLegacy = string.Equals(
            rawAllowLegacy?.Trim(),
            "true",
            StringComparison.OrdinalIgnoreCase);

        string? startedAt = NormalizeOptional(section["LegacyFallbackStartedAtUtc"]);
        string? cutoff = NormalizeOptional(section["LegacyFallbackCutoffUtc"]);

        return new AuthOptions
        {
            FirebaseProjectId = projectId,
            MetadataAddress = metadataAddress,
            AllowLegacyDeviceIdFallback = allowLegacy,
            LegacyFallbackStartedAtUtc = startedAt,
            LegacyFallbackCutoffUtc = cutoff,
            AuthenticatedPermitLimitPerMinute = ParsePositiveInt(section["AuthenticatedPermitLimitPerMinute"], 5),
            LegacyDevicePermitLimitPerMinute = ParsePositiveInt(section["LegacyDevicePermitLimitPerMinute"], 2),
            LegacyGlobalPermitLimitPerMinute = ParsePositiveInt(section["LegacyGlobalPermitLimitPerMinute"], 10),
            PreAuthIpPermitLimitPerMinute = ParsePositiveInt(section["PreAuthIpPermitLimitPerMinute"], 30)
        };
    }

    public bool TryGetValidUtcMigrationWindow(
        out DateTimeOffset startedAtUtc,
        out DateTimeOffset cutoffUtc)
    {
        startedAtUtc = default;
        cutoffUtc = default;

        if (!TryParseUtcTimestamp(LegacyFallbackStartedAtUtc, out startedAtUtc) ||
            !TryParseUtcTimestamp(LegacyFallbackCutoffUtc, out cutoffUtc))
        {
            return false;
        }

        if (cutoffUtc <= startedAtUtc)
        {
            return false;
        }

        if (cutoffUtc > startedAtUtc.AddDays(MaximumLegacyMigrationDays))
        {
            return false;
        }

        return true;
    }

    public bool IsLegacyFallbackActive(DateTimeOffset utcNow)
    {
        if (!AllowLegacyDeviceIdFallback)
        {
            return false;
        }

        if (!TryGetValidUtcMigrationWindow(out DateTimeOffset startedAtUtc, out DateTimeOffset cutoffUtc))
        {
            return false;
        }

        return utcNow >= startedAtUtc && utcNow < cutoffUtc;
    }

    private static bool TryParseUtcTimestamp(string? value, out DateTimeOffset timestampUtc)
    {
        timestampUtc = default;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();

        if (!trimmed.EndsWith("Z", StringComparison.Ordinal))
        {
            return false;
        }

        string[] acceptedFormats =
        [
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
        ];

        if (!DateTimeOffset.TryParseExact(
                trimmed,
                acceptedFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed))
        {
            return false;
        }

        if (parsed.Offset != TimeSpan.Zero)
        {
            return false;
        }

        timestampUtc = parsed;
        return true;
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int ParsePositiveInt(string? raw, int fallback)
    {
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : fallback;
    }
}
