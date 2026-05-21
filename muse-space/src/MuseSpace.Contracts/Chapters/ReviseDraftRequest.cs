namespace MuseSpace.Contracts.Chapters;

public sealed class ReviseDraftRequest
{
    /// <summary>用户修改说明（必填）。例："把第3段一句话带过的送别场景扩展成完整描写"</summary>
    public string Instruction { get; init; } = string.Empty;

    /// <summary>用户圈定的焦点段落（可选）。粘贴原文中需要重点修改的段落，Agent 会优先针对此段落处理。</summary>
    public string? SelectedPassage { get; init; }
}
