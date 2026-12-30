using System.Data;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Persistence.Repositories;

public sealed class EfChapterRepository : IChapterRepository
{
    private readonly MuseSpaceDbContext _db;
    public EfChapterRepository(MuseSpaceDbContext db) => _db = db;

    public async Task ArchiveFinalVersionAsync(Guid projectId, Guid chapterId, string finalText, CancellationToken cancellationToken = default)
    {
        _db.ChapterFinalVersions.Add(new ChapterFinalVersion
        {
            StoryProjectId = projectId, ChapterId = chapterId, FinalText = finalText,
        });
        await _db.SaveChangesAsync(cancellationToken);
    }

    public Task<List<ChapterFinalVersion>> ListFinalVersionsAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default) =>
        _db.ChapterFinalVersions.AsNoTracking()
            .Where(v => v.StoryProjectId == projectId && v.ChapterId == chapterId)
            .OrderByDescending(v => v.ArchivedAt).ToListAsync(cancellationToken);

    public async Task<List<Chapter>> GetByProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var list = await _db.Chapters
                    .Where(c => c.StoryProjectId == projectId)
                    .OrderBy(c => c.StoryOutlineId)
                    .ThenBy(c => c.Number)
                    .ToListAsync(cancellationToken);
        foreach (var c in list)
        {
            c.KeyCharacterIds ??= new List<Guid>();
            c.MustIncludePoints ??= new List<string>();
        }
        return list;
    }

    public async Task<List<Chapter>> GetByOutlineAsync(
        Guid projectId,
        Guid outlineId,
        CancellationToken cancellationToken = default)
    {
        var list = await _db.Chapters
            .Where(c => c.StoryProjectId == projectId && c.StoryOutlineId == outlineId)
            .OrderBy(c => c.Number)
            .ToListAsync(cancellationToken);
        foreach (var c in list)
        {
            c.KeyCharacterIds ??= new List<Guid>();
            c.MustIncludePoints ??= new List<string>();
        }
        return list;
    }

    public async Task<Chapter?> GetByIdAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default)
    {
        var chapter = await _db.Chapters
                    .FirstOrDefaultAsync(c => c.Id == chapterId && c.StoryProjectId == projectId, cancellationToken);
        if (chapter is not null)
        {
            chapter.KeyCharacterIds ??= new List<Guid>();
            chapter.MustIncludePoints ??= new List<string>();
        }
        return chapter;
    }

    public Task<Chapter?> GetSnapshotAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default)
        => _db.Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapterId && c.StoryProjectId == projectId, cancellationToken);

    internal async Task<bool> SaveTrackedDraftAsync(Chapter chapter, uint expectedVersion, Guid taskId,
        ChapterContinuationSource? source, CancellationToken ct)
    {
        _db.Entry(chapter).State = EntityState.Detached;
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT \"Id\" FROM background_tasks WHERE \"Id\" = {taskId} FOR UPDATE", ct);
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT \"Id\" FROM story_projects WHERE \"Id\" = {chapter.StoryProjectId} FOR SHARE", ct);
        var task = await _db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId &&
            t.StoryProjectId == chapter.StoryProjectId && t.ChapterId == chapter.Id &&
            t.ChapterVersion == expectedVersion && t.Status == BackgroundTaskStatus.Running &&
            t.TaskType == BackgroundTaskType.ChapterDraftGeneration && t.Provider != LocalDotPhases.Provider, ct);
        if (task?.StartedAt is not DateTime startedAt || startedAt + ChapterDraftTracker.RunTimeout <= DateTime.UtcNow ||
            !await _db.StoryProjects.AnyAsync(p => p.Id == chapter.StoryProjectId && p.UserId == task.UserId, ct))
            return false;

        if (source is not null)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT \"Id\" FROM chapters WHERE \"Id\" = {source.ChapterId} FOR SHARE", ct);
            var previous = await GetSnapshotAsync(chapter.StoryProjectId, source.ChapterId, ct);
            if (previous is null || previous.StoryOutlineId != source.OutlineId || previous.Number != source.Number ||
                !ChapterStoryText.Matches(previous, source.TextHash)) return false;
        }

        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT \"Id\" FROM chapters WHERE \"Id\" = {chapter.Id} FOR UPDATE", ct);
        if (startedAt + ChapterDraftTracker.RunTimeout <= DateTime.UtcNow) return false;
        var saved = await _db.Chapters.Where(c => c.Id == chapter.Id && c.StoryProjectId == chapter.StoryProjectId &&
            c.Version == expectedVersion)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DraftText, chapter.DraftText)
                .SetProperty(c => c.DraftSummary, chapter.DraftSummary)
                .SetProperty(c => c.StoryOutlineId, chapter.StoryOutlineId)
                .SetProperty(c => c.LastDraftTaskId, (Guid?)taskId)
                .SetProperty(c => c.ContractSnapshot, chapter.ContractSnapshot)
                .SetProperty(c => c.Status, chapter.Status), ct);
        if (saved != 1) return false;
        await transaction.CommitAsync(ct);
        return true;
    }

    // Private plain-draft commit cannot overwrite approved final prose or author planning fields.
    internal async Task<bool> SavePrivateDraftAsync(Guid projectId, Guid outlineId, Chapter chapter, uint expectedVersion,
        Guid taskId, Guid owner, SelectedPredecessorPin[] pins, SelectedSourceEvidenceAudit? evidence,
        LocalDotPhases.Scope scope, ChapterDraftRecoveryTrace? recoveryIntent, bool captureSavedVersion,
        CancellationToken ct)
    {
        _db.Entry(chapter).State = EntityState.Detached;
        if (chapter.Number == 1)
        {
            if (evidence is not null || pins.Length != 0) return false;
            if (!captureSavedVersion) return await SaveAsync() == 1;
        }

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (chapter.Number > 1)
        {
            // Protect the actual source chapter rows until the candidate commit.
            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM public.chapters WHERE "StoryProjectId" = {projectId}
                  AND "StoryOutlineId" = {outlineId} AND "Number" < {chapter.Number}
                 ORDER BY "Number", "Id" FOR SHARE
                """, ct);
            var approval = LocalDotPhases.ReadRecovery(scope);
            if ((approval is null) != (recoveryIntent is null) ||
                approval is not null && !await ChapterDraftRecovery.VerifyCommitAsync(_db, scope, approval,
                    taskId, recoveryIntent!, pins, ct)) return false;
            if (chapter.DraftText is null ||
                !DotLocalProofLedger.VerifyEvidence(evidence, owner, projectId, outlineId, chapter.Id, chapter.Number,
                    expectedVersion, taskId, ChapterStoryText.Fingerprint(chapter.DraftText), pins) ||
                !await StagedDerivedPublication.VerifyPreviouslySelectedAsync(_db, owner, projectId, outlineId,
                    chapter.Number, pins, ct) ||
                !await StagedDerivedPublication.SelectedEvidenceStillCurrentAsync(_db, evidence, projectId, outlineId,
                    chapter.Number, chapter.DraftText, pins, ct)) return false;
        }

        if (await SaveAsync() != 1) return false;
        if (captureSavedVersion)
            chapter.Version = await _db.Chapters.AsNoTracking()
                .Where(c => c.Id == chapter.Id && c.StoryProjectId == projectId && c.LastDraftTaskId == taskId)
                .Select(c => c.Version).SingleAsync(ct);
        await tx.CommitAsync(ct);
        return true;

        Task<int> SaveAsync() => _db.Chapters
            .Where(c => c.Id == chapter.Id && c.StoryProjectId == projectId && c.StoryOutlineId == outlineId &&
                c.Version == expectedVersion && c.FinalText == null && c.DraftText == null && c.LastDraftTaskId == null &&
                c.Status == MuseSpace.Domain.Enums.ChapterStatus.Planned)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DraftText, chapter.DraftText)
                .SetProperty(c => c.DraftSummary, chapter.DraftSummary)
                .SetProperty(c => c.LastDraftTaskId, (Guid?)taskId)
                .SetProperty(c => c.ContractSnapshot, chapter.ContractSnapshot)
                .SetProperty(c => c.Status, MuseSpace.Domain.Enums.ChapterStatus.Drafting), ct);
    }

    public async Task SaveAsync(Guid projectId, Chapter chapter, CancellationToken cancellationToken = default)
    {
        chapter.StoryProjectId = projectId;
        if (chapter.StoryOutlineId == Guid.Empty)
            chapter.StoryOutlineId = await GetOrCreateDefaultOutlineIdAsync(projectId, cancellationToken);
        // 确保集合字段非 null（兼容迁移前 DB 旧行）
        chapter.KeyCharacterIds ??= new List<Guid>();
        chapter.MustIncludePoints ??= new List<string>();
        var entry = _db.Entry(chapter);
        entry.State = await _db.Chapters.AnyAsync(c => c.Id == chapter.Id, cancellationToken)
            ? EntityState.Modified
            : EntityState.Added;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            entry.State = EntityState.Detached;
            throw;
        }
    }

    public async Task DeleteAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default)
        => await _db.Chapters
                    .Where(c => c.Id == chapterId && c.StoryProjectId == projectId)
                    .ExecuteDeleteAsync(cancellationToken);

    public async Task<int> BatchDeleteAsync(Guid projectId, IEnumerable<Guid> chapterIds, CancellationToken cancellationToken = default)
    {
        var ids = chapterIds.ToList();
        if (ids.Count == 0) return 0;
        // Scene 有级联 FK，删 Chapter 时 Scene 自动被 DB 级联删除
        return await _db.Chapters
                    .Where(c => c.StoryProjectId == projectId && ids.Contains(c.Id))
                    .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<int> DeleteBySourceSuggestionIdAsync(Guid suggestionId, CancellationToken cancellationToken = default)
        => await _db.Chapters
                    .Where(c => c.SourceSuggestionId == suggestionId)
                    .ExecuteDeleteAsync(cancellationToken);

    public async Task<int> DeleteBySourceSuggestionIdAsync(
        Guid suggestionId,
        Guid storyOutlineId,
        CancellationToken cancellationToken = default)
        => await _db.Chapters
                    .Where(c => c.SourceSuggestionId == suggestionId
                             && c.StoryOutlineId == storyOutlineId)
                    .ExecuteDeleteAsync(cancellationToken);

    public async Task<int> BatchReorderAsync(Guid projectId, IReadOnlyList<Guid> orderedChapterIds, int startNumber, CancellationToken cancellationToken = default)
    {
        if (orderedChapterIds.Count == 0) return 0;
        var first = await _db.Chapters
            .Where(c => c.StoryProjectId == projectId && orderedChapterIds.Contains(c.Id))
            .OrderBy(c => c.Number)
            .FirstOrDefaultAsync(cancellationToken);
        if (first is null) return 0;
        return await BatchReorderAsync(projectId, first.StoryOutlineId, orderedChapterIds, startNumber, cancellationToken);
    }

    public async Task<int> BatchReorderAsync(
        Guid projectId,
        Guid storyOutlineId,
        IReadOnlyList<Guid> orderedChapterIds,
        int startNumber,
        CancellationToken cancellationToken = default)
    {
        if (orderedChapterIds.Count == 0) return 0;

        // 仅加载本项目内、出现在列表中的章节，避免越权改其他项目
        var idSet = orderedChapterIds.ToHashSet();
        var chapters = await _db.Chapters
            .Where(c => c.StoryProjectId == projectId
                     && c.StoryOutlineId == storyOutlineId
                     && idSet.Contains(c.Id))
            .ToListAsync(cancellationToken);

        if (chapters.Count == 0) return 0;
        if (chapters.Count != idSet.Count)
            throw new InvalidOperationException("重排章节必须全部属于同一故事大纲");

        // 用单事务原子更新；章节编号以大纲为边界，调用方通常传入同一大纲的章节。
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var indexMap = chapters.ToDictionary(c => c.Id);
        var updated = 0;
        for (var i = 0; i < orderedChapterIds.Count; i++)
        {
            if (!indexMap.TryGetValue(orderedChapterIds[i], out var chapter)) continue;
            var target = startNumber + i;
            if (chapter.Number != target)
            {
                chapter.Number = target;
                updated++;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    private async Task<Guid> GetOrCreateDefaultOutlineIdAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var existing = await _db.StoryOutlines
            .Where(o => o.StoryProjectId == projectId && o.IsDefault)
            .OrderBy(o => o.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null) return existing.Id;

        var outline = new StoryOutline
        {
            Id = Guid.NewGuid(),
            StoryProjectId = projectId,
            Name = "原创主线",
            Mode = Domain.Enums.GenerationMode.Original,
            DivergencePolicy = Domain.Enums.DivergencePolicy.SoftCanon,
            IsDefault = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        _db.StoryOutlines.Add(outline);
        await _db.SaveChangesAsync(cancellationToken);
        return outline.Id;
    }
}
