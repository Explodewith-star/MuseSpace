namespace MuseSpace.Domain.Entities;

public sealed class ChapterDraftTrace
{
    public Guid TaskId { get; init; }
    public string Payload { get; init; } = string.Empty;
}
