using System.Text.Json.Serialization;

namespace MuseSpace.Contracts.Chapters;

public sealed class ChapterResponse
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PrivateRecoveryParentTaskId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? PrivateRecoveryChapterVersion { get; set; }

    public Guid? LastDraftTaskId { get; init; }
    public string? DraftTextHash { get; set; }
    public bool PrivateSingleSubmit { get; set; }
    public bool FirstCaseNativeDraft { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstCaseNativeRoleEvidence { get; set; }
    public bool ManagedPublication { get; set; }
    public bool ManagedPublicationCanAdopt { get; set; }
    public string? ManagedPublicationState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProtectedDraftWithheld { get; set; }
    public uint AdoptionVersion { get; set; }
    public Guid Id { get; init; }
    public Guid StoryProjectId { get; init; }
    public Guid StoryOutlineId { get; init; }
    public int Number { get; init; }
    public string? Title { get; init; }
    public string? Summary { get; init; }
    public string? DraftSummary { get; set; }
    public ChapterDraftContinuationResponse? DraftContinuation { get; set; }
    public string? Goal { get; init; }
    public ChapterIdentityPolicy? IdentityPolicy { get; set; }
    public string? IdentityPolicySha256 { get; set; }
    public bool IdentityPolicyStale { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RolePrototypeConfigurable { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool RoleContinuationEnabled { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool RoleContinuationCanPlaceNext { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RoleSelectionId { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RoleContinuationNextChapterId { get; set; }
    public int Status { get; set; }
    public int? AllowedRevealLevel { get; init; }
    public string? DraftText { get; set; }
    public string? FinalText { get; set; }
    public string? Conflict { get; init; }
    public string? EmotionCurve { get; init; }
    public List<Guid> KeyCharacterIds { get; init; } = new();
    public Dictionary<Guid, string> KeyCharacterNames { get; set; } = new();
    public List<string> MustIncludePoints { get; init; } = new();
    public string? PlanEventTags { get; init; }
    public string? EventMechanism { get; init; }
    public int? TargetWordCountMin { get; init; }
    public int? TargetWordCountMax { get; init; }
    public Guid? SourceSuggestionId { get; init; }
}
