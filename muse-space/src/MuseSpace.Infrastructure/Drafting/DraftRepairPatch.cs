using System.Text;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using System.Text.RegularExpressions;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Resolve all literal anchors against one immutable source before changing any text.</summary>
public static partial class DraftRepairPatch
{
    [GeneratedRegex(@"[。！？；，、：][，、；：]|[。！？][。]|[一二两三四五六七八九十][0-9](?=[人位名个])")]
    private static partial Regex BrokenJoin();

    internal static bool HasNewArtifact(string source, string result)
    {
        if (BrokenJoin().Count(result) > BrokenJoin().Count(source)) return true;
        // Identical dialogue can be deliberate. Check adjacent long narration only.
        static int RepeatedLines(string text)
        {
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Zip(lines.Skip(1)).Count(p => p.First.Length >= 18 && p.First == p.Second
                && p.First.IndexOfAny(['“', '「', '"']) < 0);
        }
        return RepeatedLines(result) > RepeatedLines(source);
    }

    private sealed record Edit(string? Before, string? After);
    private sealed record Patch(List<Edit?>? Edits);

    public static (string? Text, string? Error) Apply(string source, string response, DraftParagraphAudit? scope = null, int? budgetOverride = null)
    {
        if (scope is not null && (!scope.Complete || scope.Total != scope.Reviewed || scope.TextHash != ChapterStoryText.Fingerprint(source)
            || scope.Issues.Count == 0 || scope.Issues.Any(i => i.Kind != "conflict")))
            return (null, "分段定位失效或未获准修复。");
        var changes = LlmJsonExtractor.TryDeserialize<Patch>(response)?.Edits;
        if (changes is not { Count: >= 1 and <= 6 })
            return (null, "修复没有提供 1 至 6 处有效的局部替换。");
        var spans = new List<(int Start, int End, string After)>();
        var pending = scope?.Issues.Select(i => i.Point).ToHashSet();
        var budget = budgetOverride ?? Math.Min(1200, Math.Max(120, source.Length / 3));
        foreach (var edit in changes)
        {
            if (edit is null || string.IsNullOrWhiteSpace(edit.Before) || string.IsNullOrWhiteSpace(edit.After)
                || edit.Before == edit.After)
                return (null, "修复片段为空或没有修改。");
            var start = source.IndexOf(edit.Before, StringComparison.Ordinal);
            if (start < 0 || start != source.LastIndexOf(edit.Before, StringComparison.Ordinal))
                return (null, "待替换片段在原稿中缺失或重复，无法定位。");
            if (scope is not null)
            {
                var paragraph = source[..(start + edit.Before.Length)]
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
                var target = scope.Issues.FirstOrDefault(i => i.Paragraph == paragraph && i.Quote == edit.Before);
                if (target is null || edit.Before.IndexOfAny(['\r', '\n']) >= 0 || edit.After.IndexOfAny(['\r', '\n']) >= 0)
                    return (null, "补丁超出获准的原文范围。");
                pending!.Remove(target.Point);
            }
            budget -= Math.Max(edit.Before.Length, edit.After.Length);
            if (budget < 0 || edit.Before.Length == source.Length)
                return (null, "修改范围过大，已停止自动修复。");
            spans.Add((start, start + edit.Before.Length, edit.After));
        }
        if (pending?.Count > 0) return (null, "补丁未覆盖所有待修复要点。");
        var text = new StringBuilder(source.Length);
        var offset = 0;
        foreach (var (start, end, after) in spans.OrderBy(span => span.Start))
        {
            if (start < offset) return (null, "修改位置存在重叠，已停止自动修复。");
            text.Append(source, offset, start - offset).Append(after);
            offset = end;
        }
        text.Append(source, offset, source.Length - offset);
        var updated = text.ToString();
        if (updated == source) return (null, "修复未改变原稿。");
        if (HasNewArtifact(source, updated)) return (null, "修复引入了异常标点或重复段落。");
        return (updated, null);
    }
}
