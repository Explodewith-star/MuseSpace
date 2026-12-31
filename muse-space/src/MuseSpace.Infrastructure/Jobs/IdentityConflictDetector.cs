using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// 人物身份表确定性核对：同句内出现与身份表冲突的身份标签/复活表述即检出，
/// 不依赖模型自觉。状态变更（疑似死亡）只产出待作者确认项，绝不自动写表。
/// </summary>
public static class IdentityConflictDetector
{
    private static readonly string[][] IdentityGroups =
    [
        ["入梦者", "入梦的活人", "刚入梦", "外来者", "外乡人"],
        ["村民", "村里人", "本村人", "村中人"],
    ];

    private static readonly string[] ReviveWords = ["复活", "活了过来", "死而复生", "重新活过来"];
    private static readonly string[] DeathWords = ["身亡", "断了气", "没了气息", "当场死亡", "被杀死", "溺亡"];
    // 误报守卫：否定/假装语境的身份词、梦境/幻觉语境的复活词不算硬冲突
    private static readonly string[] NegationWords = ["不是", "并非", "假装", "冒充", "装作", "假扮"];
    private static readonly string[] DreamWords = ["梦里", "梦中", "幻觉", "想象", "以为", "好像看见"];

    public sealed record Finding(string CharacterName, string ConflictType, string Snippet, string Explanation, bool IsStateChange);

    public static List<Finding> Detect(IReadOnlyList<Character> characters, string draftText)
    {
        var findings = new List<Finding>();
        if (string.IsNullOrWhiteSpace(draftText)) return findings;
        // 仅句级匹配：段落级拼接会把同段共现的姓名与身份词误判为翻转
        // （回归验证 2026-12-29：入梦者姓名与「村民」同段出现即整章被拒）。
        var sentences = draftText.Split(['。', '！', '？', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var c in characters)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) continue;
            foreach (var s in sentences)
            {
                if (!s.Contains(c.Name, StringComparison.Ordinal)) continue;
                var snippet = s.Trim();
                if (snippet.Length > 100) snippet = snippet[..100];

                // 身份翻转：身份表标签所在组之外的组词同句出现
                if (!string.IsNullOrWhiteSpace(c.IdentityType))
                {
                    var ownGroup = IdentityGroups.FirstOrDefault(g =>
                        g.Any(w => c.IdentityType.Contains(w, StringComparison.Ordinal)));
                    if (ownGroup is not null)
                    {
                        foreach (var group in IdentityGroups.Where(g => g != ownGroup))
                        {
                            var hit = group.FirstOrDefault(w => IsIdentityAttribution(s, c.Name, w)
                                && !NegationWords.Any(n => s.Contains(n, StringComparison.Ordinal)));
                            if (hit is not null)
                                findings.Add(new(c.Name, "身份冲突", snippet,
                                    $"身份表标记{c.Name}为「{c.IdentityType}」，正文同句却称其为「{hit}」，身份翻转。", false));
                        }
                    }
                }

                // 已死复活
                if (string.Equals(c.LifeStatus, "Dead", StringComparison.OrdinalIgnoreCase))
                {
                    var hit = ReviveWords.FirstOrDefault(w => s.Contains(w, StringComparison.Ordinal)
                        && !DreamWords.Any(d => s.Contains(d, StringComparison.Ordinal)));
                    if (hit is not null)
                        findings.Add(new(c.Name, "已死复活", snippet,
                            $"身份表标记{c.Name}已死亡，正文却出现「{hit}」。", false));
                }

                // 疑似死亡 → 状态变更待作者确认（不自动写表；锁定亦然）
                if (!string.Equals(c.LifeStatus, "Dead", StringComparison.OrdinalIgnoreCase))
                {
                    var hit = DeathWords.FirstOrDefault(w => s.Contains(w, StringComparison.Ordinal));
                    if (hit is not null)
                        findings.Add(new(c.Name, "状态变更待确认", snippet,
                            $"正文疑似{c.Name}死亡（「{hit}」）。请作者确认后更新身份表生死状态，确认前幸存计数不变。", true));
                }
            }
        }
        return findings
            .GroupBy(f => (f.CharacterName, f.ConflictType))
            .Select(g => g.First()).ToList();
    }

    /// <summary>
    /// 身份词须构成对该角色的归属表述才算翻转：同句共现（如「唐果记：村民对尸体无反应」）
    /// 不是称其为村民。归属句式：姓名+是/为/成了+身份词、姓名+作为/身为+身份词、
    /// 姓名+以+身份词+身份、作为+身份词+的+姓名、身份词+(的)+姓名、
    /// 姓名同句内「她/他是+身份词」、姓名，身份词，/姓名（身份词）同位语。
    /// </summary>
    private static bool IsIdentityAttribution(string sentence, string name, string identityWord)
    {
        if (!sentence.Contains(identityWord, StringComparison.Ordinal)) return false;
        if (sentence.Contains($"{name}作为{identityWord}", StringComparison.Ordinal)) return true;
        if (sentence.Contains($"{name}身为{identityWord}", StringComparison.Ordinal)) return true;
        if (sentence.Contains($"{name}以{identityWord}身份", StringComparison.Ordinal)) return true;
        if (sentence.Contains($"作为{identityWord}的{name}", StringComparison.Ordinal)) return true;
        foreach (var copula in new[] { "是", "为", "成了", "就是", "乃是" })
        {
            if (sentence.Contains($"{name}{copula}{identityWord}", StringComparison.Ordinal)) return true;
            if (sentence.Contains($"她{copula}{identityWord}", StringComparison.Ordinal)) return true;
            if (sentence.Contains($"他{copula}{identityWord}", StringComparison.Ordinal)) return true;
        }
        if (sentence.Contains($"{identityWord}{name}", StringComparison.Ordinal)) return true;
        if (sentence.Contains($"{identityWord}的{name}", StringComparison.Ordinal)) return true;
        if (sentence.Contains($"{name}，{identityWord}", StringComparison.Ordinal)) return true;
        if (sentence.Contains($"{name}（{identityWord}）", StringComparison.Ordinal)) return true;
        return false;
    }

    public static (int Alive, int Dead, int Unknown) SurvivorCounts(IReadOnlyList<Character> characters)
    {
        int alive = 0, dead = 0, unknown = 0;
        foreach (var c in characters)
        {
            if (string.Equals(c.LifeStatus, "Alive", StringComparison.OrdinalIgnoreCase)) alive++;
            else if (string.Equals(c.LifeStatus, "Dead", StringComparison.OrdinalIgnoreCase)) dead++;
            else unknown++;
        }
        return (alive, dead, unknown);
    }
}
