using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace MuseSpace.Infrastructure.Drafting;

// Only author-approved whole lines may be moved. This is neither a prose check nor a fact source.
internal sealed record SceneDisclosure(string Line, string BeforeAction);
internal sealed record SceneDisclosureLayout(string Background, ImmutableDictionary<string, ImmutableArray<string>> ByAction)
{
    public static string Revision(SceneWritingInput input) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));

    public static SceneDisclosureLayout? Arrange(SceneWritingInput input, string revision,
        IEnumerable<SceneDisclosure> approved)
    {
        if (revision != Revision(input)) return null;

        var lines = input.Brief.ReplaceLineEndings("\n").Split('\n');
        var targets = input.Beats.SelectMany(b => b.Steps).Select(s => s.Proposal.Id).ToArray();
        var move = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fact in approved)
        {
            if (fact is null || string.IsNullOrWhiteSpace(fact.Line) ||
                string.IsNullOrWhiteSpace(fact.BeforeAction) ||
                lines.Count(l => l == fact.Line) != 1 || targets.Count(id => id == fact.BeforeAction) != 1 ||
                !move.TryAdd(fact.Line, fact.BeforeAction))
                return null;
        }
        if (move.Count == 0) return null;

        // Source order, independent of the order in which approvals arrived.
        return new(string.Join('\n', lines.Where(l => !move.ContainsKey(l))),
            lines.Where(move.ContainsKey).GroupBy(l => move[l])
                .ToImmutableDictionary(g => g.Key, g => g.ToImmutableArray()));
    }
}
