namespace MuseSpace.Contracts.Chapters;

/// <summary>Admission receipt only. It is not a worker execution or source-isolation verdict.</summary>
public sealed record BlankFirstChapterDraftSubmission(
    int ContractVersion, string ContinuitySourcePolicy, bool WorkerVerified, ChapterDraftTaskResponse Task);
