namespace MuseSpace.Contracts.Chapters;

/// <summary>Immutable tuple naming the candidate and the one already-published source of evidence.</summary>
public sealed record SelectedSourceEvidencePin(
    Guid OwnerId, Guid ProjectId, Guid OutlineId, Guid ChapterId, int ChapterNumber, uint BasisVersion,
    Guid TaskId, Guid SourceChapterId, int SourceNumber, uint SourceVersion, Guid SourceTaskId, string SourceFinalSha256);

public sealed record SelectedSourceEvidenceClaim(
    int CandidateStart,int CandidateLength,string CandidateQuoteSha256,
    int SourceStart,int SourceLength,string SourceQuoteSha256,string Mode);
public sealed record SelectedSourceEvidenceUnit(
    int Index,int Start,int Length,string Kind,SelectedSourceEvidenceClaim[] Claims);

/// <summary>Only bounded structural evidence is persisted. No second copy of source, candidate, or raw reply.</summary>
public sealed record SelectedSourceEvidenceAudit(
    int PolicyVersion,string State,string Reason,SelectedSourceEvidencePin? Pin,string? CandidateSha256,
    string? PromptSha256,string? ResultSha256,SelectedSourceEvidenceUnit[]? Coverage);
