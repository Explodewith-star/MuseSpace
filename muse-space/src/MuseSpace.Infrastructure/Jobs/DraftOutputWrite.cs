using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

public sealed record DraftOrigin(Guid ProjectId, Guid ChapterId, Guid TaskId, Guid OutlineId, int Number, string Hash)
{
    public bool MatchesContract(JsonElement? contract) =>
        contract is null || (contract.Value.ValueKind == JsonValueKind.Object
            && contract.Value.TryGetProperty("projectId", out var project) && project.GetGuid() == ProjectId
            && contract.Value.TryGetProperty("chapterId", out var chapter) && chapter.GetGuid() == ChapterId
            && contract.Value.TryGetProperty("outlineId", out var outline) && outline.GetGuid() == OutlineId
            && contract.Value.TryGetProperty("chapterNumber", out var number) && number.GetInt32() == Number);

    public bool Matches(Chapter? chapter, bool requiresStoryText) =>
        chapter is not null && chapter.Id == ChapterId && chapter.StoryProjectId == ProjectId
        && chapter.StoryOutlineId == OutlineId && chapter.Number == Number && chapter.LastDraftTaskId == TaskId
        && chapter.DraftText is { Length: > 0 } draft && ChapterStoryText.Fingerprint(draft) == Hash
        && (!requiresStoryText || ChapterStoryText.GetCurrent(chapter) == draft);
}

// Acquire locks only after inference. The chapter row serializes writes with
// saves and the trace row is a per-task receipt, including empty results.
public sealed class DraftOutputWrite : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly MuseSpaceDbContext _db;
    private readonly IDbContextTransaction? _transaction;
    public bool CanApply { get; private set; }
    public bool AlreadyApplied { get; private set; }
    private bool _committed;

    private DraftOutputWrite(MuseSpaceDbContext db, IDbContextTransaction? transaction)
        => (_db, _transaction) = (db, transaction);

    public static async Task<DraftOutputWrite> BeginAsync(MuseSpaceDbContext db, DraftOrigin? origin,
        string step, IReadOnlyList<DraftOutputItem> items, bool requiresStoryText = false)
    {
        if (origin is null) return new(db, null) { CanApply = true };
        var write = new DraftOutputWrite(db, await db.Database.BeginTransactionAsync());
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM chapters WHERE "Id" = {origin.ChapterId}
                  AND "StoryProjectId" = {origin.ProjectId} FOR UPDATE
                """);
            var chapter = await db.Chapters.AsNoTracking().SingleOrDefaultAsync(c =>
                c.StoryProjectId == origin.ProjectId && c.Id == origin.ChapterId);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "TaskId" FROM chapter_draft_traces WHERE "TaskId" = {origin.TaskId} FOR UPDATE
                """);
            var payload = await (from t in db.BackgroundTasks.AsNoTracking()
                join x in db.ChapterDraftTraces.AsNoTracking() on t.Id equals x.TaskId
                where t.Id == origin.TaskId && t.StoryProjectId == origin.ProjectId
                    && t.ChapterId == origin.ChapterId && t.TaskType == BackgroundTaskType.ChapterDraftGeneration
                    && t.Status == BackgroundTaskStatus.Completed
                    && t.Provider != StagedDerivedPublication.Provider
                select x.Payload).SingleOrDefaultAsync();
            if (payload is null) return write;
            var trace = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(payload, Json)!;
            if (trace.SavedTextHash != origin.Hash) return write;
            var previous = trace.PostProcessing.FirstOrDefault(row => row.Step == step);
            if (previous is not null)
            {
                write.AlreadyApplied = !previous.Archived && previous.TextHash == origin.Hash;
                return write;
            }
            write.CanApply = origin.MatchesContract(trace.Contract) && origin.Matches(chapter, requiresStoryText);
            trace.PostProcessing.Add(new(step, origin.ChapterId, origin.TaskId, origin.Hash, !write.CanApply, items));
            var updated = JsonSerializer.Serialize(trace, Json);
            await db.ChapterDraftTraces.Where(x => x.TaskId == origin.TaskId)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Payload, updated));
            if (!write.CanApply) await write.CommitAsync();
            return write;
        }
        catch
        {
            await write.DisposeAsync();
            throw;
        }
    }

    public async Task CommitAsync()
    {
        if (_transaction is not null) await _transaction.CommitAsync();
        _committed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_transaction is null) return;
        await _transaction.DisposeAsync();
        if (!_committed) _db.ChangeTracker.Clear();
    }
}
