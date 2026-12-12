using Hangfire;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.Infrastructure.Jobs;

public sealed class ChapterDraftPostProcessingJob(
    ChapterDraftTracker tasks,
    ITaskProgressService taskProgress,
    ChapterEventExtractionJob events,
    CanonFactExtractionJob facts,
    PlotThreadTrackingJob threads,
    CharacterConsistencyCheckJob characters,
    StyleConsistencyCheckJob style,
    ILogger<ChapterDraftPostProcessingJob> logger)
{
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(Guid projectId, Guid chapterId, Guid taskId, string text, Guid? userId, CancellationToken ct)
    {
        var initial = await tasks.ReadChapterAsync(projectId, chapterId, ct);
        if (initial is null)
        {
            await tasks.FinishPostProcessingAsync(taskId, "原章节已不存在，后处理已停止。", ct);
            return;
        }
        var source = new DraftOrigin(projectId, chapterId, taskId, initial.StoryOutlineId, initial.Number,
            Domain.Entities.ChapterStoryText.Fingerprint(text));
        (string Name, Func<Task<bool>> Run)[] steps =
        [
            ("章节事件", () => events.RunForDraftAsync(source, projectId, chapterId, userId)),
            ("剧情事实", () => facts.RunForDraftAsync(source, projectId, chapterId, userId)),
            ("伏笔追踪", () => threads.RunForDraftAsync(source, projectId, chapterId, userId)),
            ("角色一致性", () => characters.RunForDraftAsync(source, projectId, text, userId)),
            ("文风一致性", () => style.RunForDraftAsync(source, projectId, chapterId, text, userId)),
        ];
        var failures = new List<string>();
        string? warning = null;
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            var chapter = await tasks.ReadChapterAsync(projectId, chapterId, ct);
            if (!source.Matches(chapter, false))
            {
                warning = "章节正文已更新，旧草稿的剩余后处理已停止。";
                break;
            }
            try
            {
                if (!await step.Run()) failures.Add(step.Name);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Post-processing step {Step} failed for draft task {TaskId}", step.Name, taskId);
                failures.Add(step.Name);
            }
        }

        warning ??= failures.Count > 0 ? $"以下后处理未完成：{string.Join("、", failures)}。" : null;
        await tasks.FinishPostProcessingAsync(taskId, warning, ct);
        var task = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is not null) await taskProgress.PublishAsync(task);
    }
}
