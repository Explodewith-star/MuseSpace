using Hangfire;
using Microsoft.EntityFrameworkCore;
using System.Reflection;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

public sealed class ChapterDraftJob(
    DraftPipeline pipeline,
    ChapterDraftTracker tasks,
    IStoryOutlineRepository outlines,
    ITaskProgressService taskProgress,
    IGenerationRecordRepository generations,
    LlmProviderSelector selector,
    ILlmClient llmClient,
    MuseSpaceDbContext db,
    ILogger<ChapterDraftJob> logger)
{
    internal static readonly string BuildVersion =
        Environment.GetEnvironmentVariable("MUSESPACE_BUILD_REVISION")?.Trim() is { Length: > 0 } revision
            ? revision
            : typeof(ChapterDraftJob).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
              ?? "unknown";

    // 已入队的历史 Hangfire 调用仍使用此签名。
    public Task<bool> ExecuteAsync(Guid projectId, Guid chapterId, Guid? userId,
        GenerateChapterDraftRequest? options = null, bool skipEnqueue = false) =>
        ExecuteForChapterAsync(projectId, chapterId, userId, options, skipEnqueue, CancellationToken.None);

    public async Task<Guid?> ExecuteBatchAsync(Guid projectId, Guid chapterId, Guid? userId, CancellationToken ct)
    {
        var chapter = await tasks.ReadChapterAsync(projectId, chapterId, ct);
        if (chapter is null) return null;
        var (task, created) = await tasks.CreateAsync(chapter, userId, null, ct);
        return created && await RunAsync(task, null, true, ct) ? task.Id : null;
    }

    private async Task<bool> ExecuteForChapterAsync(Guid projectId, Guid chapterId, Guid? userId,
        GenerateChapterDraftRequest? options, bool skipEnqueue, CancellationToken ct)
    {
        var chapter = await tasks.ReadChapterAsync(projectId, chapterId, ct);
        if (chapter is null) return false;
        var (task, created) = await tasks.CreateAsync(chapter, userId, options?.RequestId, ct);
        return created && await RunAsync(task, options, skipEnqueue, ct);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteTrackedAsync(Guid taskId, Guid projectId, Guid chapterId,
        GenerateChapterDraftRequest? options, CancellationToken ct)
    {
        var task = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is { TaskType: BackgroundTaskType.ChapterDraftGeneration })
            await RunAsync(task, options, skipEnqueue: false, ct);
    }

    // Deliberately distinct queue method: an old worker cannot bind it or
    // silently deserialize this into an ordinary ExecuteTrackedAsync run.
    [AutomaticRetry(Attempts = 0)]
    public Task ExecuteBlankFirstChapterV1Async(Guid taskId, Guid projectId, Guid chapterId, CancellationToken ct)
        // Old jobs lack a persisted protected discriminator. Do not run or mutate an ambiguous task.
        => Task.CompletedTask;

    // Old workers do not recognize this method; no ordinary generation fallback.
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteApprovedBlankFirstChapterV2Async(Guid taskId, Guid projectId, Guid chapterId,
        Guid runId, string admittedDigest, CancellationToken ct)
    {
        var task = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is not { Status: BackgroundTaskStatus.Pending, TaskType: BackgroundTaskType.ApprovedBlankChapterDraft })
            return;
        if (!ApprovedBlankFirstChapter.IsStartable(task, DateTime.UtcNow))
        {
            await tasks.FinishAsync(task, BackgroundTaskStatus.Pending, "QUEUE_TIMEOUT",
                "空白首章任务已过排队时限，未运行。", ct);
            return;
        }

        var approved = ApprovedBlankFirstChapter.ReadConfigured();
        if (approved is null || !approved.MatchesTask(task, runId, admittedDigest))
        {
            await tasks.FinishAsync(task, BackgroundTaskStatus.Pending, "APPROVED_PROJECTION_REQUIRED",
                "空白首章没有匹配的固定批准资料，未执行。", ct);
            return;
        }

        // This lane deliberately suppresses the generic post-processing job. Its source loading
        // has not been approved for a writer-only first case and cannot run implicitly.
        await RunAsync(task, null, skipEnqueue: true, ct, approved);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteApprovedSelectedChapterTwoV1Async(Guid taskId, Guid projectId, Guid chapterId,
        Guid runId, string admittedDigest, CancellationToken ct)
    {
        var task = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is not { Status: BackgroundTaskStatus.Pending, TaskType: BackgroundTaskType.ApprovedSelectedChapterDraft })
            return;
        var now = DateTime.UtcNow;
        if (task.CreatedAt <= now - ChapterDraftTracker.QueueTimeout || task.CreatedAt > now)
        {
            await tasks.FinishAsync(task, BackgroundTaskStatus.Pending, "QUEUE_TIMEOUT", "第二章任务已过排队时限。", ct);
            return;
        }

        var selected = ApprovedSelectedChapterTwo.ReadConfigured();
        if (selected is null || !selected.MatchesTask(task, runId, admittedDigest))
        {
            await tasks.FinishAsync(task, BackgroundTaskStatus.Pending, "SELECTED_PREDECESSOR_REQUIRED",
                "第二章缺少与任务匹配的所选前稿，未执行。", ct);
            return;
        }
        await RunAsync(task, null, skipEnqueue: true, ct, selected: selected);
    }

    private async Task<bool> RunAsync(BackgroundTaskRecord task,
        GenerateChapterDraftRequest? options, bool skipEnqueue, CancellationToken stoppingToken,
        ApprovedBlankFirstChapter? approved = null, ApprovedSelectedChapterTwo? selected = null)
    {
        var projectId = task.StoryProjectId!.Value;
        var chapterId = task.ChapterId!.Value;
        using var scope = logger.BeginScope("Draft task {TaskId} for project {ProjectId} chapter {ChapterId}",
            task.Id, projectId, chapterId);
        var lane = selected is not null ? BackgroundTaskType.ApprovedSelectedChapterDraft
            : approved is not null ? BackgroundTaskType.ApprovedBlankChapterDraft : BackgroundTaskType.ChapterDraftGeneration;
        if (!await tasks.StartAsync(task.Id, stoppingToken, lane)) return false;
        bool protectedRun = approved is not null || selected is not null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(ChapterDraftTracker.RunTimeout);
        var ct = timeout.Token;
        DraftPipelineContext? result = null;
        var physicalHold = false;
        var trace = new ChapterDraftTraceResponse { BuildVersion = BuildVersion, ChapterVersion = task.ChapterVersion };
        trace.Steps.Add(new("Prepare", "Running", null));
        try
        {
            await tasks.SaveTraceAsync(task.Id, trace, ct);
            await PublishAsync(task, ct);
            var chosen = selected is null ? null : await selected.ReadFreshRunningAsync(tasks, db, ct);
            if (selected is not null && chosen is null)
                return await FailAsync(task, trace, "SELECTED_PREDECESSOR_UNAVAILABLE",
                    "所选前稿的任务、版本或内容已变化，未调用模型。");

            Func<CancellationToken, Task<bool>>? fresh = selected is not null
                ? async token => await selected.ReadFreshRunningAsync(tasks, db, token) is not null
                : approved is not null ? token => approved.StillFreshForTaskAsync(tasks, db, token) : null;
            if (fresh is not null && (llmClient is not RoutingLlmClient || !await fresh(ct)))
                return await FailAsync(task, trace, "APPROVED_PROJECTION_REVOKED", "受保护任务授权、来源或目标已失效，未执行。");
            using var modelGuard = fresh is null ? null
                : ((RoutingLlmClient)llmClient).GuardApprovedProjection(fresh);
            await ApplyUserLlmPreferenceAsync(task.UserId, ct);
            var model = (llmClient as RoutingLlmClient)?.RequestModel ?? selector.ActiveModel;
            await tasks.SetModelAsync(task.Id, selector.Active.ToString(), model, ct);
            uint chapterVersion;
            Guid outlineId;
            if (selected is not null)
            {
                chapterVersion = selected.ChapterVersion;
                outlineId = selected.OutlineId;
                trace.MaterialNotes.Add("第二章使用经固定授权核对的同轮前稿；没有普通承接回退。");
            }
            else if (approved is not null)
            {
                chapterVersion = approved.ChapterVersion;
                outlineId = approved.OutlineId;
                trace.MaterialNotes.Add("空白首章采用任务绑定的固定写作资料；未加载常规上下文或通用后处理。");
            }
            else
            {
                var chapter = await tasks.ReadChapterAsync(projectId, chapterId, ct);
                if (chapter is null)
                    return await FailAsync(task, trace, "CHAPTER_NOT_FOUND", "章节已删除。");
                if (chapter.Version != task.ChapterVersion)
                    return await FailAsync(task, trace, "CHAPTER_CHANGED", "章节已修改，请在当前版本上重试。");

                var outline = await outlines.GetByIdAsync(projectId, chapter.StoryOutlineId, ct)
                    ?? await outlines.GetOrCreateDefaultAsync(projectId, ct);
                chapterVersion = chapter.Version;
                outlineId = outline.Id;
            }
            trace.Steps[0] = trace.Steps[0] with { Status = "Completed" };
            string? reportedStage = null;
            result = new DraftPipelineContext
            {
                ProjectId = projectId,
                ChapterId = chapterId,
                OutlineId = outlineId,
                TaskId = task.Id,
                ExpectedChapterVersion = chapterVersion,
                Options = options,
                ContinuitySourcePolicy = selected is not null ? ChapterContract.ApprovedCh2Predecessor
                    : approved is not null ? ChapterContract.BlankFirstChapter : null,
                UsesApprovedFirstChapterProjection = approved is not null,
                ApprovedCh2PredecessorText = chosen?.Text,
                Contract = selected is not null ? selected.WriterContract(chosen!) : approved?.WriterContract(),
                CheckApprovedFirstChapterTargetAsync = fresh,
                Trace = trace,
                SaveTraceAsync = token => tasks.SaveTraceAsync(task.Id, trace, token),
                ReportStageAsync = async (step, token) =>
                {
                    var (stage, progress) = DescribeStage(step);
                    if (stage == reportedStage) return;
                    await tasks.SetStageAsync(task.Id, stage, progress, token);
                    reportedStage = stage;
                    await PublishAsync(task, token);
                },
            };

            result = await pipeline.RunAsync(result, ct);
            if (approved is not null && result.FailureCode == ChapterDraftTracker.ProtectedPhysicalHoldCode)
                physicalHold = true;
            else if (result.ShouldAbort || result.State != DraftState.Completed || string.IsNullOrWhiteSpace(result.DraftText))
            {
                var code = result.FailureCode ?? (result.RequiresReview ? "VALIDATION_REJECTED" : "PIPELINE_ERROR");
                var reason = result.AbortReason ?? "未能生成草稿，请稍后重试。";
                return await FailAsync(task, trace, code, reason, result);
            }
        }
        catch (ProtectedBlankPhysicalHoldException) when (approved is not null)
        {
            physicalHold = true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!await DraftWasSavedAsync(task, protectedRun))
                return await FailAsync(task, trace, stoppingToken.IsCancellationRequested ? "INTERRUPTED" : "MODEL_TIMEOUT",
                    stoppingToken.IsCancellationRequested ? "执行服务中断，请重试。" : "生成超过执行时限，请重试。", result);
        }
        catch (ChapterDraftTraceWriteException ex)
        {
            logger.LogWarning(ex, "Could not save chapter draft trace for task {TaskId}", task.Id);
            return await FailAsync(task, trace, "TRACE_SAVE_FAILED", "诊断快照未能保存，本次生成已停止。", result);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Chapter draft execution failed");
            if (!await DraftWasSavedAsync(task, protectedRun))
                return await FailAsync(task, trace, "PIPELINE_ERROR", "草稿生成发生意外错误，请稍后重试。", result);
        }

        // HOLD is irreversible here: failures to record or publish it must never enter ordinary
        // recovery, overwrite the outcome with a retryable failure, or resume finalization.
        if (physicalHold) return await HoldForPhysicalReceiptAsync(task, trace);

        // 草稿与任务标记在同一次章节保存中写入。若此处进程退出，恢复器可据此确认成功。
        await FinishWithTraceAsync(task, trace, null, null, postProcessingPending: !skipEnqueue);
        await PublishAsync(task, CancellationToken.None);
        if (result is { DraftText: { } text } && !skipEnqueue)
        {
            try
            {
                BackgroundJob.Enqueue<ChapterDraftPostProcessingJob>(
                    job => job.ExecuteAsync(projectId, chapterId, task.Id, text, task.UserId, CancellationToken.None));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not enqueue chapter post-processing");
                await tasks.FinishPostProcessingAsync(task.Id, "草稿已保存，后处理未能入队。", CancellationToken.None);
                await PublishAsync(task, CancellationToken.None);
            }
        }
        else if (result is null && !skipEnqueue)
        {
            await tasks.FinishPostProcessingAsync(task.Id, "草稿已保存，后处理未启动。", CancellationToken.None);
            await PublishAsync(task, CancellationToken.None);
        }
        if (result is not null)
            await LogGenerationAsync(projectId, result);
        return true;
    }

    private async Task<bool> HoldForPhysicalReceiptAsync(BackgroundTaskRecord task, ChapterDraftTraceResponse trace)
    {
        if (trace.Steps[^1] is { Status: "Running" } lastStep)
            trace.Steps[^1] = lastStep with { Status = "Interrupted" };
        // Preserve the original task/request; do not look up a generic save marker, expose a
        // candidate for adoption, start post-processing, or mark an unconfirmed send successful.
        try
        {
            await FinishWithTraceAsync(task, trace, ChapterDraftTracker.ProtectedPhysicalHoldCode,
                ChapterDraftTracker.ProtectedPhysicalHoldMessage);
        }
        catch (Exception)
        {
            // Recording can fail or have an unknown outcome. No generic failure write and no replay.
            logger.LogWarning("Could not confirm recording protected model HOLD for original task {TaskId}", task.Id);
        }

        try
        {
            // Confirm the exact original row even if finalization timed out after committing.
            var retained = await tasks.FindAsync(task.StoryProjectId!.Value, task.ChapterId!.Value,
                task.Id, CancellationToken.None);
            if (retained is not { Status: BackgroundTaskStatus.Failed,
                    FailureCode: ChapterDraftTracker.ProtectedPhysicalHoldCode } ||
                retained.Id != task.Id || retained.RequestId != task.RequestId || retained.UserId != task.UserId)
            {
                logger.LogWarning("Protected model result remains unconfirmed for original task {TaskId}; HOLD record not verified", task.Id);
            }
            else if (retained.UserId is not null)
            {
                await taskProgress.PublishAsync(retained);
            }
        }
        catch (Exception)
        {
            logger.LogWarning("Could not read or publish protected model HOLD for original task {TaskId}", task.Id);
        }
        return false;
    }

    private async Task<bool> FailAsync(BackgroundTaskRecord task, ChapterDraftTraceResponse trace,
        string code, string reason, DraftPipelineContext? result = null)
    {
        if (trace.Steps[^1] is { Status: "Running" } lastStep)
            trace.Steps[^1] = lastStep with { Status = code == "INTERRUPTED" ? "Interrupted" : "Failed" };
        var reviewable = result?.RequiresReview == true
            || code is "VALIDATION_REJECTED" or "VALIDATION_UNAVAILABLE" or "CHAPTER_CHANGED" or "TRACE_SAVE_FAILED";
        var evidence = result?.ValidationScores
            .Where(score => score.IsBlocker && !string.IsNullOrWhiteSpace(score.Evidence))
            .Select(score => new ChapterDraftValidationDetail(score.DimensionName, score.Evidence!))
            .ToList();
        await FinishWithTraceAsync(task, trace, code, reason, reviewable ? result?.DraftText : null, evidence);
        await PublishAsync(task, CancellationToken.None);
        return false;
    }

    private async Task FinishWithTraceAsync(BackgroundTaskRecord task, ChapterDraftTraceResponse trace,
        string? code, string? reason, string? candidate = null,
        IReadOnlyList<ChapterDraftValidationDetail>? evidence = null, bool postProcessingPending = false)
    {
        try
        {
            await tasks.FinishAsync(task, BackgroundTaskStatus.Running, code, reason, CancellationToken.None,
                candidate, evidence, postProcessingPending, trace);
        }
        catch (ChapterDraftTraceWriteException ex)
        {
            logger.LogWarning(ex, "Could not finalize chapter draft trace for task {TaskId}", task.Id);
            await tasks.FinishAsync(task, BackgroundTaskStatus.Running, code, reason, CancellationToken.None,
                candidate, evidence, postProcessingPending, traceWarning: "诊断记录未完整保存，页面只显示已保存的检查点。");
        }
    }

    private async Task<bool> DraftWasSavedAsync(BackgroundTaskRecord task, bool projectionOnly)
    {
        if (projectionOnly)
            return await tasks.WasApprovedDraftSavedAsync(task.StoryProjectId!.Value, task.ChapterId!.Value,
                task.Id, CancellationToken.None);
        var chapter = await tasks.ReadChapterAsync(task.StoryProjectId!.Value, task.ChapterId!.Value, CancellationToken.None);
        return chapter?.LastDraftTaskId == task.Id;
    }

    private async Task PublishAsync(BackgroundTaskRecord task, CancellationToken ct)
    {
        if (task.UserId is null) return;
        var current = await tasks.FindAsync(task.StoryProjectId!.Value, task.ChapterId!.Value, task.Id, ct);
        if (current is not null)
            await taskProgress.PublishAsync(current);
    }

    private async Task LogGenerationAsync(Guid projectId, DraftPipelineContext result)
    {
        try
        {
            await generations.AddAsync(new GenerationRecord
            {
                RequestId = result.TaskId?.ToString("N") ?? Guid.NewGuid().ToString("N"),
                StoryProjectId = projectId,
                TaskType = "chapter-draft",
                SkillName = "DraftPipeline",
                PromptVersion = "RE-v2",
                ModelName = (llmClient as RoutingLlmClient)?.RequestModel ?? selector.ActiveModel ?? "default",
                DurationMs = result.StepTimings.Values.Sum(),
                Success = true,
                InputPreview = result.Contract?.ContinuationSource is { } source
                    ? $"Continuation chapter {source.ChapterId}, final={source.IsFinal}, text hash={source.TextHash}"
                    : null,
                InputTokens = result.WriterInputTokens,
                OutputTokens = result.WriterOutputTokens,
                TotalTokens = result.WriterInputTokens + result.WriterOutputTokens,
                OutputPreview = (result.DraftText ?? string.Empty)[..Math.Min(500, result.DraftText?.Length ?? 0)],
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record generation statistics");
        }
    }

    private async Task ApplyUserLlmPreferenceAsync(Guid? userId, CancellationToken ct)
    {
        if (userId is null) return;
        var preference = await db.UserLlmPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (preference is null) return;
        if (Enum.TryParse<LlmProviderType>(preference.Provider, ignoreCase: true, out var provider))
            selector.Active = provider;
        if (!string.IsNullOrWhiteSpace(preference.ModelId))
            selector.ActiveModel = preference.ModelId;
    }

    private static (string Stage, int Progress) DescribeStage(string step) => step switch
    {
        "LlmGenerate" => ("正在生成正文", 35),
        "StructuralValidate" or "SemanticJudge" => ("正在校验草稿", 60),
        "TargetedRepair" => ("正在修复并重新校验", 75),
        "SummaryGround" => ("正在核对摘要", 80),
        "Commit" => ("正在保存草稿", 95),
        _ => ("正在准备章节上下文", 15),
    };
}
