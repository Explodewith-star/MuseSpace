using System.Text.Json;
using System.Text.Json.Serialization;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Api.Services;

internal static class ProtectedAuthorAdmission
{
    internal const string EnvironmentName = "PrivateAuthorCollaboration";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Grant(Guid OwnerId, Guid ProjectId, Guid OutlineId, Guid ChapterId,
        Guid GrantId, string BasisSha256, DateTimeOffset ExpiresUtc);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record ReviewGrant(Guid GrantId, Guid ReviewerId, DateTimeOffset ExpiresUtc);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record AdoptionGrant(Guid GrantId, Guid VersionId, Guid ReviewId, string ContentSha256,
        DateTimeOffset ExpiresUtc);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record VerifiedBackup(Guid GrantId, Guid VersionId, Guid AdoptionId, string ContentSha256,
        string ArchiveSha256);

    internal static bool IsHost(string? environment) => environment == EnvironmentName;

    internal static bool RecoveryReadOnly(IConfiguration configuration) =>
        configuration.GetValue<bool>("ProtectedAuthorAdmission:RecoveryReadOnly");

    internal static bool MatchesVerifiedBackup(IConfiguration configuration, Guid grant, Guid version,
        Guid adoption, string contentSha256)
    {
        var backup = ReadConfig<VerifiedBackup>(configuration["ProtectedAuthorAdmission:VerifiedBackup"]);
        return backup is not null && backup.GrantId == grant && backup.VersionId == version &&
            backup.AdoptionId == adoption && backup.ContentSha256 == contentSha256 && ValidSha(backup.ArchiveSha256);
    }

    internal static Grant? Read(IConfiguration configuration, string? environment)
    {
        if (!IsHost(environment) || !configuration.GetValue<bool>("ProtectedAuthorAdmission:Enabled") ||
            LocalDotPhases.Enabled || NativeFirstCaseApproval.IsConfigured)
            return null;

        var grant = ReadConfig<Grant>(configuration["ProtectedAuthorAdmission:Grant"]);
        return grant is not null && grant.OwnerId != Guid.Empty && grant.ProjectId != Guid.Empty &&
            grant.OutlineId != Guid.Empty && grant.ChapterId != Guid.Empty && grant.GrantId != Guid.Empty &&
            ValidSha(grant.BasisSha256) && Active(grant.ExpiresUtc) ? grant : null;
    }

    internal static ReviewGrant? ReadReview(IConfiguration configuration, Grant parent)
    {
        if (!configuration.GetValue<bool>("ProtectedAuthorAdmission:ReviewEnabled"))
            return null;
        var grant = ReadConfig<ReviewGrant>(configuration["ProtectedAuthorAdmission:ReviewGrant"]);
        return grant is not null && grant.GrantId == parent.GrantId && grant.ReviewerId != Guid.Empty &&
            grant.ReviewerId != parent.OwnerId && Active(grant.ExpiresUtc) ? grant : null;
    }

    internal static AdoptionGrant? ReadAdoption(IConfiguration configuration, Grant parent)
    {
        if (!configuration.GetValue<bool>("ProtectedAuthorAdmission:AdoptionEnabled"))
            return null;
        var grant = ReadConfig<AdoptionGrant>(configuration["ProtectedAuthorAdmission:AdoptionGrant"]);
        return grant is not null && grant.GrantId == parent.GrantId && grant.VersionId != Guid.Empty &&
            grant.ReviewId != Guid.Empty && ValidSha(grant.ContentSha256) && Active(grant.ExpiresUtc) ? grant : null;
    }

    private static bool ValidSha(string? sha) => sha is { Length: 64 } && sha.All(char.IsAsciiHexDigitLower);
    private static bool Active(DateTimeOffset expires) => expires.Offset == TimeSpan.Zero && expires > DateTimeOffset.UtcNow;

    private static T? ReadConfig<T>(string? raw) where T : class
    {
        if (raw is not { Length: > 0 and <= 4096 })
            return null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            // Match the persisted evidence rule for decoded names and case-insensitive readers.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in root.EnumerateObject())
                if (!names.Add(property.Name))
                    return null;

            return root.Deserialize<T>(JsonSerializerOptions.Web);
        }
        catch (JsonException) { return null; }
    }
}
