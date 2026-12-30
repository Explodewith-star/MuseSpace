namespace MuseSpace.Contracts.Characters;

public sealed class UpdateCharacterRequest
{
    public string? Name { get; init; }
    public int? Age { get; init; }
    public string? Role { get; init; }
    public string? PersonalitySummary { get; init; }
    public string? Motivation { get; init; }
    public string? SpeakingStyle { get; init; }
    public string? ForbiddenBehaviors { get; init; }
    public bool? WriterVisible { get; init; }
    public string? IdentityType { get; init; }
    public string? LifeStatus { get; init; }
    public string? CurrentLocation { get; init; }
    public bool? IdentityLocked { get; init; }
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
