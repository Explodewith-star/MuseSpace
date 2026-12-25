using Hangfire;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

public sealed class ChapterDraftPostProcessingJob(
    ChapterDraftTracker tasks,
    ITaskProgressService taskProgress,
    ChapterEventExtractionJob events,
    CanonFactExtractionJob facts,
    PlotThreadTrackingJob threads,
    CharacterConsistencyCheckJob characters,
    StyleConsistencyCheckJob style,
    ILogger<ChapterDraftPostProcessingJob> logger,
    MuseSpaceDbContext db)
{
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(Guid projectId, Guid chapterId, Guid taskId, string text, Guid? userId, CancellationToken ct)
        => await RunAsync(projectId,chapterId,taskId,text,userId,false,ct);

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteNativeFirstCaseAsync(Guid projectId,Guid chapterId,Guid taskId,string text,Guid? userId,CancellationToken ct)
        => await RunAsync(projectId,chapterId,taskId,text,userId,true,ct);
    private async Task RunAsync(Guid projectId,Guid chapterId,Guid taskId,string text,Guid? userId,bool formalRequired,CancellationToken ct)
    {
        var initial = await tasks.ReadChapterAsync(projectId, chapterId, ct);
        if (initial is null)
        {
            await tasks.FinishPostProcessingAsync(taskId, "原章节已不存在，后处理已停止。", ct);
            return;
        }
        var source = new DraftOrigin(projectId, chapterId, taskId, initial.StoryOutlineId, initial.Number,
            Domain.Entities.ChapterStoryText.Fingerprint(text));
        var original = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        var local = original?.Provider == LocalDotPhases.Provider ? LocalDotPhases.ReadScope() : null;
        if (LocalDotPhases.Enabled != (local is not null) || original?.Provider == LocalDotPhases.Provider && local is null ||
            local is not null && !await LocalReady(local, source, userId, ct))
        {
            await tasks.FinishPostProcessingAsync(taskId, "原任务范围不匹配，仅核对原任务。", ct);
            return;
        }
        if(formalRequired != NativeFirstCaseApproval.IsConfigured || !formalRequired && original?.Provider==LocalDotPhases.Provider &&
            await NativeFirstCaseApproval.IsPreparedAsync(db,projectId,chapterId,ct))
        {await tasks.FinishPostProcessingAsync(taskId,"正式首案授权不可用；原任务后处理停止。",ct);return;}
        var formal = formalRequired ? NativeFirstCaseApproval.ReadConfigured(local) : null;
        if (formal is not null && (original is null || !formal.MatchesTask(original) || !formal.MatchesSealedAdmission()
            || await formal.VerifyAsync(db,true,ct) is null))
        {
            await tasks.FinishPostProcessingAsync(taskId,"正式首案授权失效，原任务停止。",ct);
            return;
        }
        using var localLease = local is null ? null : LocalDotPhases.Bind(local, taskId, original?.RequestId, async token =>
            await LocalReady(local, source, userId, token) &&
            (formal is null || NativeFirstCaseApproval.ReadConfigured(local).Sha256 == formal.Sha256 &&
              formal.MatchesSealedAdmission() && await formal.VerifyAsync(db,true,token) is not null));
        (string Name, string Phase, Func<Task<bool>> Run)[] steps =
        [
            ("章节事件", "PostEvents", () => events.RunForDraftAsync(source, projectId, chapterId, userId)),
            ("剧情事实", "PostCanon", () => facts.RunForDraftAsync(source, projectId, chapterId, userId)),
            ("伏笔追踪", "PostThreads", () => threads.RunForDraftAsync(source, projectId, chapterId, userId)),
            ("角色一致性", "", () => characters.RunForDraftAsync(source, projectId, text, userId)),
            ("文风一致性", "", () => style.RunForDraftAsync(source, projectId, chapterId, text, userId)),
        ];
        var failures = new List<string>();
        string? warning = null;
        foreach (var step in steps)
        {
            // No extra outbound model stages in this private lane.
            if (local is not null && step.Phase.Length == 0) continue;
            using var phase = LocalDotPhases.Stage(step.Phase);
            ct.ThrowIfCancellationRequested();
            var chapter = await tasks.ReadChapterAsync(projectId, chapterId, ct);
            if (!source.Matches(chapter, false))
            {
                warning = "章节正文已更新，旧草稿的剩余后处理已停止。";
                break;
            }
            try
            {
                if (!await step.Run())
                {
                    failures.Add(step.Name);
                    if (local is not null) break;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Post-processing step {Step} failed for draft task {TaskId}", step.Name, taskId);
                failures.Add(step.Name);
                if (local is not null) break;
            }
        }

        warning ??= failures.Count > 0 ? $"以下后处理未完成：{string.Join("、", failures)}。" : null;
        await tasks.FinishPostProcessingAsync(taskId, warning, ct);
        var task = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is not null) await taskProgress.PublishAsync(task);
    }
    private async Task<bool> LocalReady(LocalDotPhases.Scope pin, DraftOrigin source, Guid? user, CancellationToken ct)
    {
        var task = await tasks.FindAsync(pin.Project, pin.Chapter, source.TaskId, ct);
        var chapter = await tasks.ReadChapterAsync(pin.Project, pin.Chapter, ct);
        return DateTimeOffset.UtcNow < pin.Expires && user == pin.Owner && chapter?.StoryOutlineId == pin.Outline
            && chapter.Number == pin.Number && source.Matches(chapter, false)
            && task is { Status: BackgroundTaskStatus.Completed, PostProcessingPending: true }
            && task.UserId == pin.Owner && task.Provider == LocalDotPhases.Provider && task.ChapterVersion == pin.Version
            && await StagedDerivedPublication.CheckPinnedSourcesAsync(db, pin.Owner, pin.Project, pin.Outline,
                pin.Chapter, pin.Number, pin.Version, source.TaskId, ct);
    }
}
