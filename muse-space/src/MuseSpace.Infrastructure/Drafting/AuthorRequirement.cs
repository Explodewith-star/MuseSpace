using System.Text.RegularExpressions;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Only the author's explicit prefix makes a point a literal constraint.</summary>
public sealed partial record AuthorRequirement(string Phrase, bool AtEnd)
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

    // Only select compact, explicit action sequences. A temporal noun such as
    // "午后" or an author literal is not a request for two separate proofs.
    [GeneratedRegex(@"^(?<prefix>[\p{IsCJKUnifiedIdeographs}]{3,36}?)(?<![午年日月天夜时身背雨雪饭餐酒战病灾])(?:之后|后)(?:又|再|便|才|随即)?(?:离开|离去|走开|离场|出发|返回|回到|退回|离席|转身|撤离|折返|离队|进门|出门|回家|离家)[\p{IsCJKUnifiedIdeographs}]{0,16}[。！]?$")]
    private static partial Regex ActionSequence();

    internal static string? SequencePrefix(string point)
    {
        var match = ActionSequence().Match(point.Trim());
        return match.Success ? match.Groups["prefix"].Value : null;
    }

    public static string ForWriter(string point) => Parse(point) switch
    {
        { AtEnd: true } rule => $"正文必须以以下原文结束，保留标点，之后不再续写：{rule.Phrase}",
        { } rule => $"正文必须连续逐字包含以下原文，保留标点：{rule.Phrase}",
        _ when SequencePrefix(point) is { } prefix =>
            $"{point}（写清「{prefix}」的实际动作及结果，再写后续动作。人物惯常行为、身份称谓和使用后的工具不能代替指定动作。）",
        _ => point
    };
}
