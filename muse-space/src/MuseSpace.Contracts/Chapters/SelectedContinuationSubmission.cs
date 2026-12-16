namespace MuseSpace.Contracts.Chapters;

public sealed record SelectedContinuationSubmission(int ContractVersion, string ContinuitySourcePolicy,
    bool WorkerVerified, ChapterDraftTaskResponse Task);
