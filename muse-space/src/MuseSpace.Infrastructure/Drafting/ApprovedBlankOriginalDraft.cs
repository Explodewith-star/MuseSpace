using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Llm.Models;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>
/// Unregistered first-draft-only execution boundary. It is not a fallback for either existing
/// chapter job. Its only outbound dependency is the independently metered bounded writer.
/// </summary>
internal sealed class ApprovedBlankOriginalDraft(
    ProtectedBlankDeepSeekOnce writer, string model, int maxOutputTokens, IOriginalDraftTrialTasks tasks)
{
    private const string WriterRules = "只根据这份批准的本章资料写首章初稿。只输出小说正文；不输出提纲、摘要、评审或解释，也不要借用旧正文。";
    internal const string TrialMarker = "OriginalDraftOnlyV1";
    internal enum Outcome { NotAdmitted, Held, Recorded }

    internal async Task<Outcome> RunOnceAsync(ApprovedBlankFirstChapter approval, BackgroundTaskRecord task,
        CancellationToken ct)
    {
        if (!approval.IsOriginalDraftTrial || !approval.MatchesTask(task, approval.RunId, approval.Sha256) ||
            task.Status != BackgroundTaskStatus.Pending || maxOutputTokens is < 1 or > 20000 ||
            string.IsNullOrWhiteSpace(model))
            return Outcome.NotAdmitted;

        try
        {
            if (!await tasks.ClaimAsync(approval, task, ct)) return Outcome.NotAdmitted;
        }
        catch (Exception) { return Outcome.Held; } // A claimed row may already exist. Never risk a send.

        // The owner request is required through task admission. Once the exact persisted task
        // is claimed, a disconnected browser must not abort its one send or discard a valid
        // settled result. Bound the accepted work independently of the HTTP request lifetime.
        using var acceptedOperation = new CancellationTokenSource(TimeSpan.FromSeconds(195));
        var accepted = acceptedOperation.Token;
        string? original = null;
        try
        {
            if (!await tasks.StillFreshAsync(approval, accepted)) return await HoldAsync(task);
            var actual = await writer.SendOnceAsync(
                new(approval.RunId, task.Id, task.UserId!.Value, approval.ProjectId, approval.ChapterId, approval.Sha256),
                "writer",
                new ChatCompletionRequest
                {
                    Model = model,
                    Thinking = new("disabled"),
                    MaxTokens = maxOutputTokens,
                    Messages =
                    [
                        new() { Role = "system", Content = WriterRules },
                        new() { Role = "user", Content = approval.OriginalDraftTrialText },
                    ],
                }, accepted);
            if (string.IsNullOrWhiteSpace(actual.Content) || !await tasks.StillFreshAsync(approval, accepted))
                return await HoldAsync(task);
            original = actual.Content; // Do not trim or amend the independently settled original bytes.
            await tasks.SaveAsync(task, new ChapterDraftTraceResponse
            {
                BuildVersion = ChapterDraftJob.BuildVersion, ChapterVersion = approval.ChapterVersion,
                WriterRequested = true, WriterResponded = true,
                WriterInputTokens = actual.InputTokens, WriterOutputTokens = actual.OutputTokens,
                OriginalDraft = original,
                OriginalDraftSha256 = MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(original),
                OriginalWriterReply = original,
                OriginalWriterReplySha256 = MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(original),
                Steps = [new(TrialMarker, "Completed", null)],
            }, accepted);
        }
        catch (Exception)
        {
            // A possible commit is checked by exact original task only below. Never re-send or
            // return an unconfirmed body. The durable transport intent is independent of this write.
        }

        if (original is not null)
        {
            try
            {
                using var readback = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var retained = await tasks.ReadAsync(task.StoryProjectId!.Value, task.ChapterId!.Value,
                    task.Id, task.UserId!.Value, readback.Token);
                if (string.Equals(retained, original, StringComparison.Ordinal)) return Outcome.Recorded;
            }
            catch (Exception) { /* No confirmed draft. */ }
        }
        return await HoldAsync(task);
    }

    private async Task<Outcome> HoldAsync(BackgroundTaskRecord task)
    {
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await tasks.HoldAsync(task, cleanup.Token);
        }
        catch (Exception) { /* The committed send intent stays occupied even when the chapter store is unavailable. */ }
        return Outcome.Held;
    }
}

internal interface IOriginalDraftTrialTasks
{
    Task<bool> ClaimAsync(ApprovedBlankFirstChapter approval, BackgroundTaskRecord task, CancellationToken ct);
    Task<bool> StillFreshAsync(ApprovedBlankFirstChapter approval, CancellationToken ct);
    Task SaveAsync(BackgroundTaskRecord task, ChapterDraftTraceResponse trace, CancellationToken ct);
    Task HoldAsync(BackgroundTaskRecord task, CancellationToken ct);
    Task<string?> ReadAsync(Guid projectId, Guid chapterId, Guid taskId, Guid ownerId, CancellationToken ct);
}

/// <summary>Reuses the existing locked task+trace commit and does not update the Chapter or enqueue.</summary>
internal sealed class OriginalDraftTrialTasks(ChapterDraftTracker tasks, MuseSpaceDbContext db) : IOriginalDraftTrialTasks
{
    public async Task<bool> ClaimAsync(ApprovedBlankFirstChapter approval, BackgroundTaskRecord task, CancellationToken ct)
        => approval.IsOriginalDraftTrial && approval.MatchesTask(task, approval.RunId, approval.Sha256) &&
            await approval.TargetMatchesAsync(db, ct) &&
            await tasks.StartAsync(task.Id, ct, BackgroundTaskType.ApprovedBlankOriginalDraft);

    public Task<bool> StillFreshAsync(ApprovedBlankFirstChapter approval, CancellationToken ct)
        => approval.IsOriginalDraftTrial ? approval.StillFreshForTaskAsync(tasks, db, ct) : Task.FromResult(false);

    public Task SaveAsync(BackgroundTaskRecord task, ChapterDraftTraceResponse trace, CancellationToken ct) =>
        task.TaskType == BackgroundTaskType.ApprovedBlankOriginalDraft && !string.IsNullOrWhiteSpace(trace.OriginalDraft)
            ? tasks.FinishAsync(task, BackgroundTaskStatus.Running, null, null, ct, trace: trace)
            : Task.CompletedTask;

    public Task HoldAsync(BackgroundTaskRecord task, CancellationToken ct) =>
        task.TaskType == BackgroundTaskType.ApprovedBlankOriginalDraft
            ? tasks.FinishAsync(task, BackgroundTaskStatus.Running, ChapterDraftTracker.ProtectedPhysicalHoldCode,
                ChapterDraftTracker.ProtectedPhysicalHoldMessage, ct)
            : Task.CompletedTask;

    public async Task<string?> ReadAsync(Guid projectId, Guid chapterId, Guid taskId, Guid ownerId, CancellationToken ct)
    {
        if (!await db.StoryProjects.AsNoTracking().AnyAsync(p => p.Id == projectId && p.UserId == ownerId, ct))
            return null;
        var exact = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        if (exact is not { Status: BackgroundTaskStatus.Completed, TaskType: BackgroundTaskType.ApprovedBlankOriginalDraft } ||
            exact.UserId != ownerId)
            return null;
        var result = await tasks.ReadTraceAsync(projectId, chapterId, taskId, ct, ownerId);
        return result is { Task.Status: "Completed", Trace: { WriterRequested: true, WriterResponded: true } trace } &&
            trace.Steps is [{ Step: ApprovedBlankOriginalDraft.TrialMarker, Status: "Completed" }]
            ? trace.OriginalDraft : null;
    }
}
