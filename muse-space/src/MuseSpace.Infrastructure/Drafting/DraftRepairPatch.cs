using System.Text;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Resolve all literal anchors against one immutable source before changing any text.</summary>
public static class DraftRepairPatch
{
    private sealed record Edit(string? Before, string? After);
    private sealed record Patch(List<Edit?>? Edits);

    public static (string? Text, string? Error) Apply(string source, string response)
    {
        var changes = LlmJsonExtractor.TryDeserialize<Patch>(response)?.Edits;
        if (changes is not { Count: >= 1 and <= 6 })
            return (null, "修复没有提供 1 至 6 处有效的局部替换。");
        var spans = new List<(int Start, int End, string After)>();
        var budget = Math.Min(1200, Math.Max(120, source.Length / 3));
        foreach (var edit in changes)
        {
            if (edit is null || string.IsNullOrWhiteSpace(edit.Before) || string.IsNullOrWhiteSpace(edit.After)
                || edit.Before == edit.After)
                return (null, "修复片段为空或没有修改。");
            var start = source.IndexOf(edit.Before, StringComparison.Ordinal);
            if (start < 0 || start != source.LastIndexOf(edit.Before, StringComparison.Ordinal))
                return (null, "待替换片段在原稿中缺失或重复，无法定位。");
            budget -= Math.Max(edit.Before.Length, edit.After.Length);
            if (budget < 0 || edit.Before.Length == source.Length)
                return (null, "修改范围过大，已停止自动修复。");
            spans.Add((start, start + edit.Before.Length, edit.After));
        }
        var text = new StringBuilder(source.Length);
        var offset = 0;
        foreach (var (start, end, after) in spans.OrderBy(span => span.Start))
        {
            if (start < offset) return (null, "修改位置存在重叠，已停止自动修复。");
            text.Append(source, offset, start - offset).Append(after);
            offset = end;
        }
        text.Append(source, offset, source.Length - offset);
        return text.ToString() == source ? (null, "修复未改变原稿。") : (text.ToString(), null);
    }
}
