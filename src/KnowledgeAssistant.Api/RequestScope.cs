using System.Security.Claims;
using System.Text.Json;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.Api;

/// <summary>
/// Derives request scope only from validated token claims. Client-supplied tenant/user ids are
/// never accepted. Username claims are deliberately not treated as ACL principals; use the
/// stable Keycloak subject id for user grants.
/// </summary>
public static class RequestScope
{
    public static string Tenant(ClaimsPrincipal principal)
    {
        var tenant = principal.FindFirst("tenant_id")?.Value;
        if (string.IsNullOrWhiteSpace(tenant) || tenant.Length > 128 ||
            tenant.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new UnauthorizedAccessException("A valid tenant claim is required.");
        return tenant;
    }

    public static string Subject(ClaimsPrincipal principal)
    {
        var subject = principal.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 256)
            throw new UnauthorizedAccessException("A valid subject claim is required.");
        return subject;
    }

    public static AccessScope From(ClaimsPrincipal principal)
    {
        var tenant = Tenant(principal);
        var subject = Subject(principal);
        var groups = Values(principal, "groups").ToHashSet(StringComparer.Ordinal);
        var roles = Values(principal, "roles").ToHashSet(StringComparer.Ordinal);
        AddRealmAccessRoles(principal, roles);
        return new AccessScope(tenant, new HashSet<string>(StringComparer.Ordinal) { subject }, groups, roles, roles.Contains("administrator"));
    }

    private static IEnumerable<string> Values(ClaimsPrincipal principal, string claimType)
    {
        foreach (var claim in principal.FindAll(claimType))
        {
            var value = claim.Value;
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.TrimStart().StartsWith('['))
            {
                string[]? parsed = null;
                try { parsed = JsonSerializer.Deserialize<string[]>(value); }
                catch (JsonException) { }
                if (parsed is not null)
                {
                    foreach (var item in parsed)
                        if (!string.IsNullOrWhiteSpace(item)) yield return item;
                    continue;
                }
            }
            yield return value;
        }
    }

    private static void AddRealmAccessRoles(ClaimsPrincipal principal, HashSet<string> roles)
    {
        var raw = principal.FindFirst("realm_access")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (!document.RootElement.TryGetProperty("roles", out var array) || array.ValueKind != JsonValueKind.Array) return;
            foreach (var role in array.EnumerateArray())
                if (role.ValueKind == JsonValueKind.String && role.GetString() is { Length: > 0 } value)
                    roles.Add(value);
        }
        catch (JsonException)
        {
            // A malformed realm_access claim simply contributes no roles.
        }
    }
}
