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
    string? TraceWarning);

public sealed record ChapterDraftValidationDetail(string Dimension, string Evidence);
