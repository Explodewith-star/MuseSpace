namespace MuseSpace.Contracts.WorldRules;

public sealed class CreateWorldRuleRequest
{
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Category { get; init; }
    public int Priority { get; init; } = 5;
    public bool IsHardConstraint { get; init; }
    /// <summary>写手可见（默认 true；含真相的规则请设 false 仅供评审）。</summary>
    public bool WriterVisible { get; init; } = true;
    public string? RuleKind { get; init; }
    public string? Boundary { get; init; }
    public string? Exceptions { get; init; }
    public bool IsLocked { get; init; }
    public string? ForbiddenPhrases { get; init; }
}
