using MuseSpace.Domain.Entities;

namespace MuseSpace.Application.Abstractions.Repositories;

public interface IChapterRepository
{
    Task<List<Chapter>> GetByProjectAsync(Guid projectId, CancellationToken cancellationToken = default);
    Task<List<Chapter>> GetByOutlineAsync(Guid projectId, Guid outlineId, CancellationToken cancellationToken = default);
    Task<Chapter?> GetByIdAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default);
    Task<Chapter?> GetSnapshotAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default)
        => GetByIdAsync(projectId, chapterId, cancellationToken);
    Task SaveAsync(Guid projectId, Chapter chapter, CancellationToken cancellationToken = default);
    /// <summary>归档被替换的旧定稿（默认实现为空，EF 实现落库）。</summary>
    Task ArchiveFinalVersionAsync(Guid projectId, Guid chapterId, string finalText, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
    Task<List<ChapterFinalVersion>> ListFinalVersionsAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default)
        => Task.FromResult(new List<ChapterFinalVersion>());
    Task DeleteAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default);
    /// <summary>批量删除指定 ID 的章节（级联删除关联 Scene）。</summary>
    Task<int> BatchDeleteAsync(Guid projectId, IEnumerable<Guid> chapterIds, CancellationToken cancellationToken = default);
    /// <summary>删除由指定大纲建议导入的所有章节。</summary>
    Task<int> DeleteBySourceSuggestionIdAsync(Guid suggestionId, CancellationToken cancellationToken = default);
    /// <summary>删除由指定大纲建议导入且属于指定大纲的所有章节。</summary>
    Task<int> DeleteBySourceSuggestionIdAsync(Guid suggestionId, Guid storyOutlineId, CancellationToken cancellationToken = default);
    /// <summary>按 <paramref name="orderedChapterIds"/> 顺序重排章节 Number，从 <paramref name="startNumber"/> 起。返回实际更新数量。</summary>
    Task<int> BatchReorderAsync(Guid projectId, IReadOnlyList<Guid> orderedChapterIds, int startNumber, CancellationToken cancellationToken = default);
    /// <summary>按 <paramref name="orderedChapterIds"/> 顺序重排指定大纲内的章节 Number。</summary>
    Task<int> BatchReorderAsync(Guid projectId, Guid storyOutlineId, IReadOnlyList<Guid> orderedChapterIds, int startNumber, CancellationToken cancellationToken = default);
}
