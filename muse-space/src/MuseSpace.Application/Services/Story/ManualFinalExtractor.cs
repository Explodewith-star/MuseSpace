using MuseSpace.Domain.Entities;

namespace MuseSpace.Application.Services.Story;

/// <summary>P1-3 手工定稿自动抽取（确定性，无模型调用）：从定稿正文抽事件/Canon/伏笔候选，
/// 生成待作者确认清单；作者在建议页确认后才落表，绝不自动写入正式资料。</summary>
public static class ManualFinalExtractor
{
    public sealed record EventCandidate(string EventType, string EventText, bool IsIrreversible);
    public sealed record FactCandidate(string FactType, string FactKey, string FactValue, string Notes);
    public sealed record ThreadCandidate(string Title, string Description);
    public sealed record Extraction(
        IReadOnlyList<EventCandidate> Events,
        IReadOnlyList<FactCandidate> Facts,
        IReadOnlyList<ThreadCandidate> Threads);

    private static readonly (string Type, string[] Words, bool Irreversible)[] EventWords =
    [
        ("Death", ["身亡", "断了气", "没了气息", "当场死亡", "被杀死", "溺亡", "死去"], true),
        ("Reveal", ["拆开", "揭开", "真相", "原来是", "发现了"], false),
        ("Promise", ["答应", "约定", "约好", "发誓", "保证"], false),
        ("Departure", ["离开了", "走出了", "登船", "远行"], false),
        ("Return", ["回来了", "返回了", "折返"], false),
        ("Conflict", ["打了起来", "动手", "争吵", "翻脸"], false),
    ];

    private static readonly string[] ThreadWords =
        ["还没", "尚未", "等到", "等着", "月底", "下一次", "总有一天", "答应", "约定", "约好", "未了", "欠"];

    public static Extraction Extract(string finalText, IReadOnlyList<Character> characters)
    {
        var events = new List<EventCandidate>();
        var facts = new List<FactCandidate>();
        var threads = new List<ThreadCandidate>();
        if (string.IsNullOrWhiteSpace(finalText)) return new(events, facts, threads);
        var names = characters.Select(c => c.Name).Where(n => n.Length >= 2).Distinct().ToList();
        var sentences = finalText.Split(['。', '！', '？', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length is >= 6 and <= 160).ToList();

        foreach (var sentence in sentences)
        {
            var mentioned = names.Where(n => sentence.Contains(n, StringComparison.Ordinal)).ToList();
            if (mentioned.Count > 0 && events.Count < 5)
            {
                foreach (var (type, words, irreversible) in EventWords)
                {
                    if (!words.Any(w => sentence.Contains(w, StringComparison.Ordinal))) continue;
                    if (events.All(e => e.EventText != sentence))
                        events.Add(new EventCandidate(type, sentence, irreversible));
                    break;
                }
            }
            foreach (var name in mentioned)
            {
                if (EventWords[0].Words.Any(w => sentence.Contains(w, StringComparison.Ordinal)))
                    AddFact(facts, new("LifeStatus", $"LifeStatus:{name}", "Dead", sentence));
                else if (sentence.Contains("失踪", StringComparison.Ordinal))
                    AddFact(facts, new("LifeStatus", $"LifeStatus:{name}", "Missing", sentence));
                if (sentence.Contains("结婚", StringComparison.Ordinal) || sentence.Contains("成亲", StringComparison.Ordinal))
                    AddFact(facts, new("Relationship", $"Relationship:{name}", "Married", sentence));
                else if (sentence.Contains("订婚", StringComparison.Ordinal))
                    AddFact(facts, new("Relationship", $"Relationship:{name}", "Engaged", sentence));
            }
            if (threads.Count < 3 && ThreadWords.Any(w => sentence.Contains(w, StringComparison.Ordinal))
                && (mentioned.Count > 0 || sentence.Contains('「')))
            {
                var title = sentence.Length <= 24 ? sentence : sentence[..24] + "…";
                if (threads.All(t => t.Description != sentence))
                    threads.Add(new ThreadCandidate($"待回收：{title}", sentence));
            }
        }
        return new(events, facts, threads);
    }

    private static void AddFact(List<FactCandidate> facts, FactCandidate fact)
    {
        if (facts.All(f => f.FactKey != fact.FactKey)) facts.Add(fact);
    }
}
