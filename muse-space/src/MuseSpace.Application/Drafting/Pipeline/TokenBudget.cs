using MuseSpace.Application.Abstractions.Llm;

namespace MuseSpace.Application.Drafting.Pipeline;

/// <summary>
/// RE S1-3: Token 预算分配器。
/// 根据模型窗口上限，按固定比例给 Prompt 各段落分配 Token 配额，
/// 各 ContextStep 必须在配额内截断/压缩内容。
/// </summary>
public sealed class TokenBudget
{
    /// <summary>模型上下文窗口总 Token 数</summary>
    public int ModelContextWindow { get; }

    /// <summary>期望输出保留区（不可占用）</summary>
    public int ReservedForOutput { get; }

    /// <summary>可用于 Prompt 的总 Token 数</summary>
    public int AvailableForPrompt => ModelContextWindow - ReservedForOutput;

    // ── 各段落分配 ──
    public int SystemPrompt { get; private set; }
    public int ProjectAndOutline { get; private set; }
    public int RecentSummaries { get; private set; }
    public int CharacterCards { get; private set; }
    public int WorldRules { get; private set; }
    public int MemoryFacts { get; private set; }
    public int NovelContext { get; private set; }
    public int StyleAndBoundary { get; private set; }
    public int SceneGoalBlock { get; private set; }
    public int PreviousChapterTail { get; private set; }

    /// <summary>已分配 Token 总和</summary>
    public int TotalAllocated =>
        SystemPrompt + ProjectAndOutline + RecentSummaries + CharacterCards +
        WorldRules + MemoryFacts + NovelContext + StyleAndBoundary +
        SceneGoalBlock + PreviousChapterTail;

    /// <summary>剩余未分配 Token（用于动态再分配）</summary>
    public int Remaining => AvailableForPrompt - TotalAllocated;

    private TokenBudget(int modelContextWindow, int reservedForOutput)
    {
        ModelContextWindow = modelContextWindow;
        ReservedForOutput = reservedForOutput;
    }

    /// <summary>
    /// 按默认比例创建预算。
    /// 配比基于 scene-v1 模板的典型使用场景调优。
    /// </summary>
    public static TokenBudget CreateDefault(int modelContextWindow = 128_000, int reservedForOutput = 8_000)
    {
        var budget = new TokenBudget(modelContextWindow, reservedForOutput);
        int pool = budget.AvailableForPrompt;

        // 固定段落（基本不需要截断）
        budget.SystemPrompt = (int)(pool * 0.04);       // ~4,800
        budget.StyleAndBoundary = (int)(pool * 0.03);    // ~3,600
        budget.SceneGoalBlock = (int)(pool * 0.04);      // ~4,800

        // 上下文段落（可能需要截断）
        budget.ProjectAndOutline = (int)(pool * 0.06);   // ~7,200
        budget.RecentSummaries = (int)(pool * 0.10);     // ~12,000
        budget.CharacterCards = (int)(pool * 0.12);      // ~14,400
        budget.WorldRules = (int)(pool * 0.06);          // ~7,200
        budget.MemoryFacts = (int)(pool * 0.10);         // ~12,000
        budget.NovelContext = (int)(pool * 0.08);         // ~9,600
        budget.PreviousChapterTail = (int)(pool * 0.03); // ~3,600

        // 合计 ~66% = ~79,200，剩余 ~34% 作为弹性 buffer
        return budget;
    }

    /// <summary>
    /// 将某段落的剩余配额转移到另一段落（用于动态再分配）。
    /// </summary>
    public void Transfer(string fromSegment, string toSegment, int tokens)
    {
        if (tokens <= 0) return;
        AdjustSegment(fromSegment, -tokens);
        AdjustSegment(toSegment, tokens);
    }

    private void AdjustSegment(string segment, int delta)
    {
        switch (segment)
        {
            case nameof(SystemPrompt): SystemPrompt += delta; break;
            case nameof(ProjectAndOutline): ProjectAndOutline += delta; break;
            case nameof(RecentSummaries): RecentSummaries += delta; break;
            case nameof(CharacterCards): CharacterCards += delta; break;
            case nameof(WorldRules): WorldRules += delta; break;
            case nameof(MemoryFacts): MemoryFacts += delta; break;
            case nameof(NovelContext): NovelContext += delta; break;
            case nameof(StyleAndBoundary): StyleAndBoundary += delta; break;
            case nameof(SceneGoalBlock): SceneGoalBlock += delta; break;
            case nameof(PreviousChapterTail): PreviousChapterTail += delta; break;
            default: throw new ArgumentException($"Unknown segment: {segment}");
        }
    }
}
