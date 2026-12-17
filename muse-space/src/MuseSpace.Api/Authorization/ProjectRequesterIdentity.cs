using System.Security.Claims;

namespace MuseSpace.Api.Authorization;

/// <summary>One authenticated primary subject, or an unambiguously anonymous visitor.</summary>
internal static class ProjectRequesterIdentity
{
    internal static bool TryRead(ClaimsPrincipal principal, out Guid? userId)
    {
        userId = null;
        var authenticated = principal.Identities.Where(i => i.IsAuthenticated).Take(2).ToArray();
        if (authenticated.Length == 0)
            return principal.Identity?.IsAuthenticated != true; // anonymous claims are not an authenticated subject
        if (authenticated.Length != 1 || !ReferenceEquals(principal.Identity, authenticated[0]))
            return false;

        var identifiers = authenticated[0].FindAll(ClaimTypes.NameIdentifier).Take(2).ToArray();
        if (identifiers.Length != 1 || !Guid.TryParse(identifiers[0].Value, out var person) || person == Guid.Empty)
            return false;

        userId = person;
        return true;
    }
}
