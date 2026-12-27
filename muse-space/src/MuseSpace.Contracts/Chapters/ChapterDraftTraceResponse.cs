using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseSpace.Contracts.Chapters;

public sealed record ChapterDraftRunSummary(
    Guid Id, string Status, string? Stage, string? FailureCode, string? ErrorMessage,
    DateTime CreatedAt, string? Provider, string? Model,
    bool PostProcessingPending, string? PostProcessingWarning, string? TraceWarning);

public sealed record ChapterDraftRunPage(
    IReadOnlyList<ChapterDraftRunSummary> Runs, int? NewerOffset, int? OlderOffset, string? ApiRevision = null);

public sealed record ChapterDraftTraceDetails(
    ChapterDraftRunSummary Task, ChapterDraftTraceResponse? Trace, string? CandidateText);

public sealed class ChapterDraftTraceResponse
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SubmissionSha256 { get; set; }
    public required string BuildVersion { get; init; }
    public long? ChapterVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChapterDraftRecoveryTrace? RecoveryAttempt { get; set; }
    public JsonElement? Contract { get; set; }
    public ChapterDraftWriterInput? WriterInput { get; set; }
    public bool WriterRequested { get; set; }
    public bool WriterResponded { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ModelDispatchStarted { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChapterWriterReceipt? WriterReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChapterWriterReceipt? OpeningWriterReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalOpeningReply { get; set; }
    public int WriterInputTokens { get; set; }
    public int WriterOutputTokens { get; set; }
    public List<DraftOutputTrace> PostProcessing { get; init; } = [];
    public List<StagedDerivedOutput> StagedDerived { get; init; } = [];
    public DerivedPublicationDecision? DerivedPublication { get; set; }
    public SelectedSourceEvidenceAudit? SelectedSourceEvidence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? SyntheticRetrySavedVersion { get; set; }
    public string? SavedTextHash { get; set; }
    public string? SavedSummary { get; set; }
    public string? OriginalDraft { get; set; }
    public string? OriginalDraftSha256 { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? RoleSemanticReply { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? RoleSemanticReplySha256 { get; set; }
    public string? OriginalWriterReplySha256 { get; set; }
    public string? OriginalWriterReply { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalWriterProtocol { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalStructuredBody { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalStructuredBodySha256 { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalRenderedDraftSha256 { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalRenderedSummary { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalRenderedSummarySha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChapterSummaryEvidenceTrace? SummaryEvidence { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? RequiredSummaryEvidenceProtocol { get; set; }
    public List<ChapterDraftStepTrace> Steps { get; init; } = [];
    public List<ChapterDraftMaterialTrace> Materials { get; init; } = [];
    public List<string> MaterialNotes { get; init; } = [];
    public List<string> StructuralIssues { get; init; } = [];
    public List<DraftParagraphAudit> ParagraphAudits { get; init; } = [];
    public List<ChapterDraftReviewTrace> Reviews { get; init; } = [];
    public List<ChapterDraftRepairTrace> Repairs { get; init; } = [];
}

public sealed record ChapterWriterReceipt(Guid TaskId, Guid? RequestId, string? ResponseId,
    DateTimeOffset ObservedAt, bool Complete, bool UsageRecorded, int InputTokens = 0, int OutputTokens = 0);

public sealed record ChapterDraftWriterInput(
    string Template, string TemplateVersion, string TemplateHash, string SystemPrompt, string UserPrompt,
    IReadOnlyList<ChapterDraftPromptField> Fields, int EstimatedTokens, int? TokenBudget);

public sealed record ChapterDraftPromptField(string Key, bool HasValue, bool InTemplate);

public sealed record ChapterDraftStepTrace(string Step, string Status, long? DurationMs);

public sealed record ChapterDraftMaterialTrace(Guid Id, string Kind, string Label, string Reason, string? PromptField);

public sealed record ChapterDraftReviewTrace(
    int Round, string Status, double? OverallScore, IReadOnlyList<ChapterDraftScoreTrace> Scores,
    IReadOnlyList<ChapterDraftPointTrace> MustInclude, string? Evidence, string? RepairInstruction,
    string SystemPrompt, string UserPrompt, int Attempt = 1,
    string? TextHash = null, string? ReviewModel = null, string? RuleVersion = null,
    string? ModelEvidence = null, IReadOnlyList<string>? ProgramChecks = null,
    IReadOnlyList<int>? RecheckedIndexes = null);

public sealed record ChapterDraftScoreTrace(string Dimension, double Score, bool Blocking, string? Evidence);

public sealed record ChapterDraftPointTrace(
    int Index, bool? Met, bool EvidenceFound, string? Evidence, IReadOnlyList<string>? EvidenceExcerpts = null,
    string? Requirement = null, bool? LiteralMatched = null, string? Finding = null, string? Reason = null, bool QuotesRestored = false,
    string? ModelFinding = null, string? ModelReason = null);

public sealed record ChapterDraftRepairTrace(int Round, string? Instruction, string? Output,
    string? SystemPrompt = null, string? UserPrompt = null, string? SourceTextHash = null, string? Error = null);

public sealed record DraftOutputTrace(string Step, Guid ChapterId, Guid TaskId, string TextHash,
    bool Archived, IReadOnlyList<DraftOutputItem> Items);
public sealed record DraftOutputItem(string Title, string? Detail, Guid? TargetId = null, string? Excerpt = null);

public sealed record DraftParagraphAudit(int Round, string TextHash, int Total, int Reviewed, int Calls,
    bool Complete, IReadOnlyList<DraftParagraphIssue> Issues);
public sealed record DraftParagraphIssue(int Paragraph, string Kind, int Point, string Quote, string Reason);

public sealed record StagedDerivedOutput(string Step, Guid OwnerId, Guid ProjectId, Guid OutlineId, Guid ChapterId,
    int ChapterNumber, Guid TaskId, uint ReadyVersion, string TextHash, string PayloadHash, JsonElement Payload);

public sealed record DerivedPublicationDecision(Guid Id, Guid OwnerId, Guid ProjectId, Guid OutlineId, Guid ChapterId,
    int ChapterNumber, Guid TaskId, uint ReadyVersion, uint SelectedVersion, string TextHash,
    IReadOnlyDictionary<string, string> StageHashes, DateTime SelectedAt);
