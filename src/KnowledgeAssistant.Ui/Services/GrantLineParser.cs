using KnowledgeAssistant.Ui.Models;

namespace KnowledgeAssistant.Ui.Services;

/// <summary>Parses the compact ACL editor format: one <c>Type:value</c> grant per line.</summary>
public static class GrantLineParser
{
    private static readonly HashSet<string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "User", "Group", "Role"
    };

    public static IReadOnlyList<PermissionInputDto> Parse(string? text)
    {
        var grants = new List<PermissionInputDto>();
        foreach (var rawLine in (text ?? string.Empty).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var separator = line.IndexOf(':');
            if (separator <= 0 || separator == line.Length - 1)
                throw new FormatException($"'{line}' is not a valid grant. Use User:<id>, Group:<name> or Role:<name>.");

            var type = line[..separator].Trim();
            var id = line[(separator + 1)..].Trim();
            if (!AllowedTypes.Contains(type))
                throw new FormatException($"'{type}' is not a valid principal type. Use User, Group or Role.");
            if (id.Length == 0)
                throw new FormatException($"The principal ID is missing in '{line}'.");

            var canonicalType = char.ToUpperInvariant(type[0]) + type[1..].ToLowerInvariant();
            grants.Add(new PermissionInputDto(canonicalType, id));
        }

        return grants
            .DistinctBy(grant => (grant.PrincipalType, grant.PrincipalId))
            .ToArray();
    }
}
