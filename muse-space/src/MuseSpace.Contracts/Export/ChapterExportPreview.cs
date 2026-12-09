namespace MuseSpace.Contracts.Export;

public sealed record ChapterExportPreview(
    int TotalCount,
    int ChapterCount,
    IReadOnlyList<SkippedExportChapter> Skipped,
    string Version);

public sealed record SkippedExportChapter(int Number, string? Title, string Reason);
