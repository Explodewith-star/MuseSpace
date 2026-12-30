namespace MuseSpace.Contracts.Chapters;

public sealed class UpdateChapterRequest
{
    public string? Title { get; init; }
    public string? Summary { get; init; }
    public string? Goal { get; init; }
    public ChapterIdentityPolicy? IdentityPolicy { get; init; }
    public uint? IdentityPolicyExpectedChapterVersion { get; init; }
    public string? DraftText { get; init; }
    public string? FinalText { get; init; }
    public int? Status { get; init; }
    public int? AllowedRevealLevel { get; init; }
    public string? Conflict { get; init; }
    public string? EmotionCurve { get; init; }
    public List<Guid>? KeyCharacterIds { get; init; }
    public List<string>? MustIncludePoints { get; init; }
    public string? PlanEventTags { get; init; }
    public string? EventMechanism { get; init; }
    public int? TargetWordCountMin { get; init; }
    public int? TargetWordCountMax { get; init; }
}
