using System.Text.RegularExpressions;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Only explicit, unambiguous declarations in this draft. No inferred or transitive aliases.</summary>
internal sealed partial class DraftNames
{
    [GeneratedRegex(@"(?:^|[。！？\n])[\t ]*(?<name>[\p{IsCJKUnifiedIdeographs}]{2,4})(?:又名|也叫|小名叫|绰号叫|外号叫)(?<alias>[\p{IsCJKUnifiedIdeographs}]{2,4})(?=[。！\n]|$)")]
    private static partial Regex Declaration();

    private readonly Dictionary<string, (string Owner, int Start)> _aliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ambiguous = new(StringComparer.Ordinal);

    internal DraftNames(string text)
    {
        foreach (Match match in Declaration().Matches(text))
        {
            var name = match.Groups["name"].Value;
            var alias = match.Groups["alias"].Value;
            if (name == alias) continue;
            if (_aliases.TryGetValue(alias, out var previous) && previous.Owner != name)
                _ambiguous.Add(alias);
            _aliases.TryAdd(alias, (name, match.Index + match.Length));
        }
    }

    internal string Resolve(string name, int position) =>
        _aliases.TryGetValue(name, out var entry) && entry.Start <= position
        && !_ambiguous.Contains(name) && !_aliases.ContainsKey(entry.Owner) ? entry.Owner : name;
}
