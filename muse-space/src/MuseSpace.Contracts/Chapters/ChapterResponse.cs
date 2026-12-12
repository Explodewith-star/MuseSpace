namespace MuseSpace.Contracts.Chapters;

public sealed class ChapterResponse
{
    public Guid? LastDraftTaskId { get; init; }
    public string? DraftTextHash { get; set; }
    public Guid Id { get; init; }
    public Guid StoryProjectId { get; init; }
    public Guid StoryOutlineId { get; init; }
    public int Number { get; init; }
    public string? Title { get; init; }
    public string? Summary { get; init; }
    public string? DraftSummary { get; init; }
    public ChapterDraftContinuationResponse? DraftContinuation { get; set; }
    public string? Goal { get; init; }
    public int Status { get; set; }
    public int? AllowedRevealLevel { get; init; }
    public string? DraftText { get; init; }
    public string? FinalText { get; init; }
    public string? Conflict { get; init; }
    public string? EmotionCurve { get; init; }
    public List<Guid> KeyCharacterIds { get; init; } = new();
    public Dictionary<Guid, string> KeyCharacterNames { get; set; } = new();
    public List<string> MustIncludePoints { get; init; } = new();
    public Guid? SourceSuggestionId { get; init; }
}
