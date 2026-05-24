namespace MuseSpace.Application.Abstractions.Skills;

public class SkillResult
{
    public bool Success { get; init; }
    public string Output { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
    public string SkillName { get; init; } = string.Empty;
    public string? PromptVersion { get; init; }
    public long DurationMs { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }

    /// <summary>
    /// 实际发送给 LLM 的完整 Prompt（system + user 拼接）。
    /// 仅用于排查"草稿与计划不匹配"等问题，注意可能很长。
    /// </summary>
    public string? RenderedPrompt { get; init; }

    /// <summary>
    /// 由 LLM 输出 JSON 中提取的 summary 字段（本章实际内容一句话摘要）。
    /// 仅 scene-draft 技能在成功解析 JSON 时填充，其余为 null。
    /// </summary>
    public string? DraftSummary { get; init; }
}
