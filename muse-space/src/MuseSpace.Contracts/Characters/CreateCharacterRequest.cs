namespace MuseSpace.Contracts.Characters;

public sealed class CreateCharacterRequest
{
    public string Name { get; init; } = string.Empty;
    public int? Age { get; init; }
    public string? Role { get; init; }
    public string? PersonalitySummary { get; init; }
    public string? Motivation { get; init; }
    public string? SpeakingStyle { get; init; }
    public string? ForbiddenBehaviors { get; init; }
    /// <summary>写手可见（默认 true；含秘密的角色卡请设 false）。</summary>
    public bool WriterVisible { get; init; } = true;
    public string? IdentityType { get; init; }
    public string? LifeStatus { get; init; }
    public string? CurrentLocation { get; init; }
    public bool IdentityLocked { get; init; }
    public string? Relationships { get; init; }
    public string? InjuryState { get; init; }
    public string? BodyTemperature { get; init; }
    public string? Stance { get; init; }
    public string? ArcStage { get; init; }
    public int? LastAppearanceChapter { get; init; }
    public string? SignatureActions { get; init; }
    public string? ValuesAnchor { get; init; }
    public string? PublicSecrets { get; init; }
    public string? PrivateSecrets { get; init; }
    public string? CurrentState { get; init; }
    public string? Tags { get; init; }
}
