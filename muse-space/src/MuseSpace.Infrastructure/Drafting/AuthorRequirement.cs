namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Only the author's explicit prefix makes a point a literal constraint.</summary>
public sealed record AuthorRequirement(string Phrase, bool AtEnd)
{
    public const string Exact = "【逐字】";
    public const string Ending = "【章末逐字】";

    public static AuthorRequirement? Parse(string point)
    {
        var text = point.Trim();
        if (text.StartsWith(Ending, StringComparison.Ordinal)) return new(text[Ending.Length..].Trim(), true);
        if (text.StartsWith(Exact, StringComparison.Ordinal)) return new(text[Exact.Length..].Trim(), false);
        return null;
    }

    public bool Matches(string draft) => Phrase.Length != 0 && (AtEnd
        ? draft.TrimEnd().EndsWith(Phrase, StringComparison.Ordinal)
        : draft.Contains(Phrase, StringComparison.Ordinal));

    public static string ForWriter(string point) => Parse(point) switch
    {
        { AtEnd: true } rule => $"正文必须以以下原文结束，保留标点，之后不再续写：{rule.Phrase}",
        { } rule => $"正文必须连续逐字包含以下原文，保留标点：{rule.Phrase}",
        _ => point
    };
}
