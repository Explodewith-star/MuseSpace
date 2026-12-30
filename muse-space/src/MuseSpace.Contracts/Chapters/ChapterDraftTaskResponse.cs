using System.Text.Json.Serialization;

namespace MuseSpace.Contracts.Chapters;

public sealed record ChapterDraftTaskResponse(
    Guid Id,
    Guid? RequestId,
    Guid ChapterId,
    string Status,
    string? Stage,
    string? ErrorMessage,
    string? FailureCode,
    string? PostProcessingWarning,
    bool PostProcessingPending,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    long? DurationMs,
    string? Provider,
    string? Model,
    Guid? ReviewTaskId,
    string? CandidateText,
    int CandidateLength,
    IReadOnlyList<ChapterDraftValidationDetail> Validation,
    string? TraceWarning,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RecoveryAttemptId = null,
    string? ReceiptState = null,
    string? CostState = null,
    bool? CanSubmitNewRequest = null);

public sealed record ChapterDraftValidationDetail(string Dimension, string Evidence);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ChapterDraftRecoveryRequest(Guid RequestId, Guid ExpectedFailedTaskId,
    uint ExpectedChapterVersion, string Instruction);

public sealed record ChapterDraftRecoveryTrace(Guid AttemptId, Guid ParentTaskId, Guid TaskId, Guid RequestId,
    uint BasisVersion, string ChapterPlanSha256, string InstructionSha256, string ParentTraceSha256,
    ChapterDraftRecoverySource[] SelectedPredecessors);

public sealed record ChapterDraftRecoverySource(Guid ChapterId, Guid TaskId, uint Version, string FinalSha256, string SummarySha256);
