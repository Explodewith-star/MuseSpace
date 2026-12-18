using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Drafting;

public sealed record OriginalDraftTrialStatus(
    int PolicyVersion, string State, Guid OwnerId, Guid ProjectId, Guid BranchId, Guid OutlineId,
    Guid ChapterId, uint ChapterVersion, Guid TaskId, Guid RequestId);
public sealed record OriginalDraftTrialSubmission(Guid TaskId, Guid RequestId, uint ChapterVersion);

public interface IOriginalDraftTrialRuntime
{
    Task<OriginalDraftTrialStatus?> ReadAsync(Guid owner, Guid project, Guid chapter, Guid? originalTask, CancellationToken ct);
    Task<OriginalDraftTrialStatus?> SubmitAsync(Guid owner, Guid project, Guid chapter, OriginalDraftTrialSubmission submission, CancellationToken ct);
}

public static class OriginalDraftTrialRegistration
{
    public static IServiceCollection AddOriginalDraftTrial(this IServiceCollection services, IConfiguration? configuration = null)
    {
        services.AddScoped<IOriginalDraftTrialRuntime, OriginalDraftTrialRuntime>();
        if (ConfiguredOriginalDraftTrialRoute.ReadFactory(configuration) is { } factory)
            services.AddSingleton<IOriginalDraftTrialRouteAuthority>(_ => factory());
        return services;
    }
}

/// <summary>
/// Only a separately verified existing deployment can supply this capability. A value in
/// generic app/LLM settings is not a provider grant or proof that the one-send ledger is live.
/// Complete deployment configuration permits a read-only query of the independent meter;
/// it is not itself a grant or permission to send.
/// </summary>
internal interface IOriginalDraftTrialRouteAuthority
{
    Task<OriginalDraftTrialRoute?> ReadCurrentAsync(ProtectedBlankScope binding, CancellationToken ct);
}

internal sealed record OriginalDraftTrialRoute(
    ProtectedBlankScope Binding, ProtectedBlankDeepSeekOnce Writer, string Model, int MaxOutputTokens,
    DateTimeOffset AdmitUntilUtc);

internal sealed class OriginalDraftTrialRuntime(
    ChapterDraftTracker tracker, MuseSpaceDbContext db, IEnumerable<IOriginalDraftTrialRouteAuthority> routes)
    : IOriginalDraftTrialRuntime
{
    public async Task<OriginalDraftTrialStatus?> ReadAsync(
        Guid owner, Guid project, Guid chapter, Guid? originalTask, CancellationToken ct)
    {
        var found = await ResolveAsync(owner, project, chapter, originalTask, ct);
        if (found is not { } row) return null;
        var (approval, task) = row;
        if (task.Status != BackgroundTaskStatus.Pending)
            return await ReadRetainedAsync(owner, approval, task, ct);

        // An explicit readback never makes a pending task look ready to submit again.
        if (originalTask.HasValue) return Describe(owner, approval, "held");
        return await ReadLiveRouteAsync(owner, approval, task, ct) is null ? null : Describe(owner, approval, "ready");
    }

    public async Task<OriginalDraftTrialStatus?> SubmitAsync(Guid owner, Guid project, Guid chapter,
        OriginalDraftTrialSubmission submission, CancellationToken ct)
    {
        var found = await ResolveAsync(owner, project, chapter, submission.TaskId, ct);
        if (found is not { } row) return null;
        var (approval, task) = row;
        if (submission.RequestId != approval.RequestId || submission.ChapterVersion != approval.ChapterVersion)
            return null;
        if (task.Status != BackgroundTaskStatus.Pending)
            return await ReadRetainedAsync(owner, approval, task, ct); // same task, no more calls

        var route = await ReadLiveRouteAsync(owner, approval, task, ct);
        if (route is null) return null;
        var original = new ApprovedBlankOriginalDraft(route.Writer, route.Model, route.MaxOutputTokens,
            new OriginalDraftTrialTasks(tracker, db));
        _ = await original.RunOnceAsync(approval, task, ct);
        // Persisted work above survives client disconnect. No response read is needed for a
        // disconnected client; a later owner GET can read the exact retained task.
        ct.ThrowIfCancellationRequested();
        // No manuscript in POST/status. Only the independently scoped existing trace can show it.
        var final = await ResolveAsync(owner, project, chapter, submission.TaskId, ct);
        return final is { } latest
            ? await ReadRetainedAsync(owner, latest.Approval, latest.Record, ct)
            : null;
    }

    private async Task<(ApprovedBlankFirstChapter Approval, BackgroundTaskRecord Record)?> ResolveAsync(
        Guid owner, Guid project, Guid chapter, Guid? originalTask, CancellationToken ct)
    {
        var approval = ApprovedBlankFirstChapter.ReadConfiguredForOriginalDraft();
        if (approval is not { IsOriginalDraftTrial: true } ||
            (originalTask.HasValue && originalTask.Value != approval.TaskId) ||
            !approval.MatchesAdmission(owner, project, chapter, approval.RequestId))
            return null;
        if (!await db.StoryProjects.AsNoTracking().AnyAsync(p => p.Id == project && p.UserId == owner, ct))
            return null;
        // GET is read-only. Neither discovery nor submit can mint new task/request IDs.
        var task = await tracker.FindAsync(project, chapter, approval.TaskId, ct);
        return task is not null && approval.MatchesTask(task, approval.RunId, approval.Sha256)
            ? (approval, task) : null;
    }

    private async Task<OriginalDraftTrialRoute?> ReadLiveRouteAsync(Guid owner,
        ApprovedBlankFirstChapter approval, BackgroundTaskRecord task, CancellationToken ct)
    {
        var permitted = routes.Take(2).ToArray();
        var now = DateTime.UtcNow;
        if (permitted.Length != 1 || task.CreatedAt > now || task.CreatedAt <= now - ChapterDraftTracker.QueueTimeout ||
            !await approval.TargetMatchesAsync(db, ct))
            return null;
        var binding = new ProtectedBlankScope(approval.RunId, task.Id, owner, approval.ProjectId, approval.ChapterId, approval.Sha256);
        var route = await permitted[0].ReadCurrentAsync(binding, ct);
        return route is { MaxOutputTokens: > 0 and <= 20000, Writer: not null } && route.Binding == binding &&
            !string.IsNullOrWhiteSpace(route.Model) && route.AdmitUntilUtc > DateTimeOffset.UtcNow ? route : null;
    }

    private async Task<OriginalDraftTrialStatus> ReadRetainedAsync(Guid owner, ApprovedBlankFirstChapter approval,
        BackgroundTaskRecord task, CancellationToken ct)
    {
        if (task.Status == BackgroundTaskStatus.Running) return Describe(owner, approval, "waiting");
        if (task.Status == BackgroundTaskStatus.Completed)
        {
            var raw = await new OriginalDraftTrialTasks(tracker, db)
                .ReadAsync(approval.ProjectId, approval.ChapterId, approval.TaskId, owner, ct);
            if (raw is not null) return Describe(owner, approval, "saved");
        }
        return Describe(owner, approval, "held");
    }

    private static OriginalDraftTrialStatus Describe(Guid owner, ApprovedBlankFirstChapter approval, string state)
        => new(1, state, owner, approval.ProjectId, approval.BranchId, approval.OutlineId, approval.ChapterId,
            approval.ChapterVersion, approval.TaskId, approval.RequestId);
}
