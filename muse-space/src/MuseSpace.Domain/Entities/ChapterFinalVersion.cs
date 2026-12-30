namespace MuseSpace.Domain.Entities;

/// <summary>定稿被新草稿采纳替换前的旧定稿归档，可读回。</summary>
public class ChapterFinalVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }
    public Guid ChapterId { get; set; }
    public string FinalText { get; set; } = string.Empty;
    public DateTime ArchivedAt { get; set; } = DateTime.UtcNow;
}
