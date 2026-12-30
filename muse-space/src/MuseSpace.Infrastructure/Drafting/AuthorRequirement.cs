using System.Text.RegularExpressions;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Only the author's explicit prefix makes a point a literal constraint.</summary>
public sealed partial record AuthorRequirement(string Phrase, bool AtEnd)
{
    public const string Exact = "【逐字】";
    public const string Ending = "【章末逐字】";
    /// <summary>否定约束要点：要求某事不在本章出现。天然无正面引文，
    /// 评审以 basis=absence + 核查范围声明证明，证据门单独核验。</summary>
    public const string Negative = "【否定约束】";

    public static bool IsNegative(string point) =>
        point.TrimStart().StartsWith(Negative, StringComparison.Ordinal);

    public static string NegativeText(string point) =>
        IsNegative(point) ? point.Trim()[Negative.Length..].Trim() : point.Trim();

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

    [GeneratedRegex(@"(?:第一次|首次)[^，。！？]{0,18}(?:没能|没有|没|未能|未)(?<verb>[\p{IsCJKUnifiedIdeographs}]{2,4}?)[^，。！？]{0,12}[，,；。]\s*(?:第二次|再次|这次)(?:才|终于|又|却|成功地?)?\k<verb>")]
    private static partial Regex RetryAction();

    internal static string? RetryVerb(string point) =>
        Parse(point) is null && RetryAction().Match(point) is { Success: true } match ? match.Groups["verb"].Value : null;

    [GeneratedRegex(@"^[\p{IsCJKUnifiedIdeographs}]{1,6}打开了?[\p{IsCJKUnifiedIdeographs}]{0,9}[门窗盖箱盒][。！]?$")]
    private static partial Regex Opening();

    internal static bool IsOpening(string point) => Opening().IsMatch(point.Trim());

    [GeneratedRegex(@"^[\p{IsCJKUnifiedIdeographs}]{2,4}(?:又名|小名叫|外号叫|绰号叫)(?<alias>[\p{IsCJKUnifiedIdeographs}]{2,4})[。！]?$")]
    private static partial Regex AliasDeclaration();

    internal static string? RequiredAlias(string point) =>
        AliasDeclaration().Match(point.Trim()) is { Success: true } match ? match.Groups["alias"].Value : null;

    public static string ForWriter(string point) => IsNegative(point)
        ? $"本章禁止出现以下内容，不要写出、暗示或提前揭示：{NegativeText(point)}"
        : Parse(point) switch
    {
        { AtEnd: true } rule => $"正文必须以以下原文结束，保留标点，之后不再续写：{rule.Phrase}",
        { } rule => $"正文必须连续逐字包含以下原文，保留标点：{rule.Phrase}",
        _ when SequencePrefix(point) is { } prefix =>
            $"{point}（写清「{prefix}」的实际动作及结果，再写后续动作。人物惯常行为、身份称谓和使用后的工具不能代替指定动作。）",
        _ when RequiredAlias(point) is { } alias =>
            $"{point}（让读者从实际称呼或叙述中看到「{alias}」这个名字，并明白它指的是谁。）",
        _ when IsOpening(point) =>
            $"{point}（让指定人物亲手完成开启。在同一句中写出人名、开启动作与物件。不要换人或写反方向。）",
        _ when RetryVerb(point) is { } verb =>
            $"{point}（分清第一次失手与第二次真正「{verb}」的时机和结果，写明同一执行者，勿以事后补救替代当时成功。）",
        _ when DraftQuantityCheck.ExpectedAfterReturn(point) is { } count =>
            $"{point}（安排四个可见的节拍。离开前先用一句环境描写明确场内共有几个人，接着写出谁走出去、谁走回来，最后用画面写清仍有{count}人在场。首尾都用中文数词加“人”，别用对话报数或仅用代词。）",
        _ => point
    };
}
