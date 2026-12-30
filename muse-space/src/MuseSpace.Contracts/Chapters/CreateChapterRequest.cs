namespace MuseSpace.Contracts.Chapters;

public sealed class CreateChapterRequest
{
    public int Number { get; init; }
    public Guid? StoryOutlineId { get; init; }
    public string? Title { get; init; }
    public string? Summary { get; init; }
    public string? Goal { get; init; }
    public string? Conflict { get; init; }
    public string? EmotionCurve { get; init; }
    public List<Guid>? KeyCharacterIds { get; init; }
    public List<string>? MustIncludePoints { get; init; }
    public string? PlanEventTags { get; init; }
    public string? EventMechanism { get; init; }
    public int? TargetWordCountMin { get; init; }
    public int? TargetWordCountMax { get; init; }
    public int? AllowedRevealLevel { get; init; }
}
