namespace MuseSpace.Contracts.Chapters;

public sealed record ChapterDraftContinuationResponse(
    Guid ChapterId, int Number, string? Title, bool IsFinal, bool HasChanged);
