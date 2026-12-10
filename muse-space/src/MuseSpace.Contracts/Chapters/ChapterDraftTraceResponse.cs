using System.Text.Json;

namespace MuseSpace.Contracts.Chapters;

public sealed record ChapterDraftRunSummary(
    Guid Id, string Status, string? Stage, string? FailureCode, string? ErrorMessage,
    DateTime CreatedAt, string? Provider, string? Model,
    bool PostProcessingPending, string? PostProcessingWarning, string? TraceWarning);

public sealed record ChapterDraftRunPage(
    IReadOnlyList<ChapterDraftRunSummary> Runs, int? NewerOffset, int? OlderOffset);

public sealed record ChapterDraftTraceDetails(
    ChapterDraftRunSummary Task, ChapterDraftTraceResponse? Trace, string? CandidateText);

public sealed class ChapterDraftTraceResponse
{
    public required string BuildVersion { get; init; }
    public long? ChapterVersion { get; init; }
    public JsonElement? Contract { get; set; }
    public ChapterDraftWriterInput? WriterInput { get; set; }
    public bool WriterRequested { get; set; }
    public bool WriterResponded { get; set; }
    public int WriterInputTokens { get; set; }
    public int WriterOutputTokens { get; set; }
    public string? OriginalDraft { get; set; }
    public List<ChapterDraftStepTrace> Steps { get; init; } = [];
    public List<ChapterDraftMaterialTrace> Materials { get; init; } = [];
    public List<string> MaterialNotes { get; init; } = [];
    public List<string> StructuralIssues { get; init; } = [];
    public List<ChapterDraftReviewTrace> Reviews { get; init; } = [];
    public List<ChapterDraftRepairTrace> Repairs { get; init; } = [];
}

public sealed record ChapterDraftWriterInput(
    string Template, string TemplateVersion, string TemplateHash, string SystemPrompt, string UserPrompt,
    IReadOnlyList<ChapterDraftPromptField> Fields, int EstimatedTokens, int? TokenBudget);

public sealed record ChapterDraftPromptField(string Key, bool HasValue, bool InTemplate);

public sealed record ChapterDraftStepTrace(string Step, string Status, long? DurationMs);

public sealed record ChapterDraftMaterialTrace(Guid Id, string Kind, string Label, string Reason, string? PromptField);

public sealed record ChapterDraftReviewTrace(
    int Round, string Status, double? OverallScore, IReadOnlyList<ChapterDraftScoreTrace> Scores,
    IReadOnlyList<ChapterDraftPointTrace> MustInclude, string? Evidence, string? RepairInstruction,
    string SystemPrompt, string UserPrompt, int Attempt = 1);

public sealed record ChapterDraftScoreTrace(string Dimension, double Score, bool Blocking, string? Evidence);

public sealed record ChapterDraftPointTrace(
    int Index, bool? Met, bool EvidenceFound, string? Evidence, IReadOnlyList<string>? EvidenceExcerpts = null);

public sealed record ChapterDraftRepairTrace(int Round, string? Instruction, string? Output);
