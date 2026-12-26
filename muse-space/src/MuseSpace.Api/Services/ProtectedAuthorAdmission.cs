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

    internal static bool IsHost(string? environment) => environment == EnvironmentName;

    internal static Grant? Read(IConfiguration configuration, string? environment)
    {
        if (!IsHost(environment) || !configuration.GetValue<bool>("ProtectedAuthorAdmission:Enabled") ||
            LocalDotPhases.Enabled || NativeFirstCaseApproval.IsConfigured ||
            configuration["ProtectedAuthorAdmission:Grant"] is not { Length: > 0 and <= 4096 } raw)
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

            var grant = root.Deserialize<Grant>(JsonSerializerOptions.Web);
            return grant is not null && grant.OwnerId != Guid.Empty && grant.ProjectId != Guid.Empty &&
                grant.OutlineId != Guid.Empty && grant.ChapterId != Guid.Empty && grant.GrantId != Guid.Empty &&
                grant.BasisSha256 is { Length: 64 } sha && sha.All(char.IsAsciiHexDigitLower) &&
                grant.ExpiresUtc.Offset == TimeSpan.Zero && grant.ExpiresUtc > DateTimeOffset.UtcNow
                ? grant : null;
        }
        catch (JsonException) { return null; }
    }
}
