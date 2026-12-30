using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.Api.Hangfire;

public sealed class ChapterDraftRecoveryService(
    IServiceScopeFactory scopeFactory,
    ILogger<ChapterDraftRecoveryService> logger) : BackgroundService
{
    private const string TraceInterrupted = "执行中断，诊断记录可能仅包含已保存的检查点。";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RecoverAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Chapter draft recovery scan failed");
            }
        }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<ChapterDraftTracker>();
        var notifications = scope.ServiceProvider.GetRequiredService<ITaskProgressService>();
        foreach (var task in await tasks.FindExpiredAsync(ct))
        {
            var projected = task.TaskType != BackgroundTaskType.ChapterDraftGeneration;
            var saved = projected
                ? await tasks.WasApprovedDraftSavedAsync(task.StoryProjectId!.Value, task.ChapterId!.Value, task.Id, ct)
                : (await tasks.ReadChapterAsync(task.StoryProjectId!.Value, task.ChapterId!.Value, ct))?.LastDraftTaskId == task.Id;
            if (saved)
            {
                await tasks.FinishAsync(task, task.Status, null, null, ct, postProcessingPending: !projected,
                    traceWarning: TraceInterrupted);
                if (!projected)
                    await tasks.FinishPostProcessingAsync(task.Id, "草稿已保存，后处理在运行中断后未能确认。", ct);
            }
            else if (task.Status == BackgroundTaskStatus.Pending)
            {
                var code = task.HangfireJobId is null ? "ENQUEUE_INTERRUPTED" : "QUEUE_TIMEOUT";
                await tasks.FinishAsync(task, task.Status, code, "任务未开始执行。请查看原任务的排队结果。", ct);
            }
            else
            {
                await tasks.FinishAsync(task, task.Status, ChapterDraftTracker.ExpiredReceipt, ChapterDraftTracker.UnconfirmedReceiptMessage, ct,
                    traceWarning: TraceInterrupted);
            }
            await PublishAsync(tasks, notifications, task, ct);
        }

        foreach (var task in await tasks.FindExpiredPostProcessingAsync(ct))
        {
            await tasks.FinishPostProcessingAsync(task.Id, "草稿已保存，后处理超时或中断。", ct);
            await PublishAsync(tasks, notifications, task, ct);
        }
    }

    private static async Task PublishAsync(ChapterDraftTracker tasks, ITaskProgressService notifications,
        BackgroundTaskRecord task, CancellationToken ct)
    {
        var current = await tasks.FindAsync(task.StoryProjectId!.Value, task.ChapterId!.Value, task.Id, ct);
        if (current is not null) await notifications.PublishAsync(current);
    }
}
