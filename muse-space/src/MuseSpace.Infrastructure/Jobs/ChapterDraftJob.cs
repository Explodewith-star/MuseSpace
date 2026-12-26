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
        if (task is { TaskType: BackgroundTaskType.ChapterDraftGeneration } &&
            !await tasks.HasSubmissionFingerprintAsync(task.Id, ct))
            await RunAsync(task, options, skipEnqueue: false, ct);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteReceiptTrackedAsync(Guid taskId, Guid projectId, Guid chapterId,
        GenerateChapterDraftRequest options, CancellationToken ct)
    {
        var task = await tasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is { TaskType: BackgroundTaskType.ChapterDraftGeneration, Status: BackgroundTaskStatus.Pending } &&
            task.RequestId == options.RequestId && await tasks.MatchesSubmissionAsync(task.Id,
                ChapterDraftTracker.SubmissionFingerprint(options), ct))
            await RunAsync(task, options, skipEnqueue: false, ct);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteNativeFirstCaseAsync(Guid taskId,Guid projectId,Guid chapterId,Guid runId,string approvalSha,CancellationToken ct)
    {
        var task=await tasks.FindAsync(projectId,chapterId,taskId,ct);
        if(task is not {TaskType:BackgroundTaskType.ChapterDraftGeneration,Status:BackgroundTaskStatus.Pending}) return;
        NativeFirstCaseApproval a;
        try
        {
            a=NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
            if (a.IsSyntheticRetry && taskId != a.ActiveBinding.TaskId) return;
            if(a.Value.RunId!=runId||a.ActiveBinding.ApprovalSha256!=approvalSha||!a.MatchesTask(task)) throw new LocalDotHoldException();
        }
        catch(LocalDotHoldException)
        {await tasks.FinishAsync(task,BackgroundTaskStatus.Pending,"LOCAL_DOT_HOLD","正式首案授权缺失或不匹配；原任务停止。",ct);return;}
        using var observation = a.ObserveSyntheticWorker();
        if (a.IsSyntheticRetry && observation is null) return;
        await RunAsync(task,null,false,ct,formalRequired:true);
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
        ApprovedBlankFirstChapter? approved = null, ApprovedSelectedChapterTwo? selected = null, bool formalRequired = false)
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
        var syntheticRetry = false;
        var ordinary = !protectedRun && task.Provider != LocalDotPhases.Provider;
        var trace = new ChapterDraftTraceResponse
        {
            BuildVersion = BuildVersion, ChapterVersion = task.ChapterVersion,
            ModelDispatchStarted = ordinary ? false : null
        };
        trace.Steps.Add(new("Prepare", "Running", null));
        try
        {
            if (!protectedRun && task.Provider != LocalDotPhases.Provider &&
                !await db.StoryProjects.AsNoTracking().AnyAsync(p => p.Id == projectId && p.UserId == task.UserId, ct))
                return await FailAsync(task, trace, "DRAFT_ACCESS_CHANGED", "原作者的项目权限已变化，任务未调用写手。");
            if(protectedRun && await tasks.ReadChapterAsync(projectId,chapterId,ct) is { } configured &&
               (configured.IdentityPolicyJson is not null || configured.IdentityPolicyStale))
                return await FailAsync(task,trace,"IDENTITY_POLICY_REQUIRES_NATIVE_V2","已确认身份清单不得通过旧受保护生成入口。",null);
            var recoveryScope = task.Provider == LocalDotPhases.Provider ? LocalDotPhases.ReadScope() : null;
            var recovery = task.Provider == LocalDotPhases.Provider ? LocalDotPhases.ReadRecovery(recoveryScope) : null;
            trace.RecoveryAttempt = task.Provider == LocalDotPhases.Provider
                ? await ChapterDraftRecovery.ReadAttemptAsync(db, task.Id, ct) : null;
            if ((recovery is null) != (trace.RecoveryAttempt is null) ||
                recovery is not null && !await ChapterDraftRecovery.VerifyRunningAsync(db, recoveryScope!, recovery,
                    task, trace.RecoveryAttempt!, ct))
                throw new LocalDotHoldException();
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
            var local = task.Provider == LocalDotPhases.Provider ? LocalDotPhases.ReadScope() : null;
            if (LocalDotPhases.Enabled != (local is not null) || task.Provider == LocalDotPhases.Provider && local is null ||
                local is not null && (protectedRun || skipEnqueue || !await LocalReady(local, task, ct)))
                throw new LocalDotHoldException();
            if (!formalRequired && task.Provider == LocalDotPhases.Provider && await NativeFirstCaseApproval.IsPreparedAsync(db,projectId,chapterId,ct))
                throw new LocalDotHoldException();
            if (formalRequired != NativeFirstCaseApproval.IsConfigured) throw new LocalDotHoldException();
            var formal = formalRequired ? NativeFirstCaseApproval.ReadConfigured(local) : null;
            syntheticRetry = formal?.IsSyntheticRetry == true;
            var formalChapter = formal is null ? null : syntheticRetry
                ? await formal.VerifySyntheticRetryAsync(db, tasks, ct)
                : await formal.VerifyAsync(db, false, ct);
            if (formal is not null && (local is null || formalChapter is null || !formal.MatchesTask(task)
                || !formal.MatchesSealedAdmission() || options is not null || recovery is not null || protectedRun))
                throw new LocalDotHoldException();
            async Task<bool> FormalFresh(CancellationToken token)
            {
                if (formal is null) return true;
                var current = NativeFirstCaseApproval.ReadConfigured(local);
                if (current.ActiveBinding != formal.ActiveBinding || !current.MatchesTask(task)) return false;
                return (syntheticRetry ? await current.VerifySyntheticRetryAsync(db, tasks, token)
                    : await current.VerifyAsync(db, false, token)) is not null;
            }
            using var localLease = local is null ? null : LocalDotPhases.Bind(local, task.Id, task.RequestId, async token =>
                await LocalReady(local, task, token, requireSourcePin: true) && await FormalFresh(token) &&
                (recovery is null || await ChapterDraftRecovery.VerifyRunningAsync(db, local, recovery, task, trace.RecoveryAttempt!, token)));
            if (local is not null) selector.Active = LlmProviderType.DotCloud;
            else await ApplyUserLlmPreferenceAsync(task.UserId, ct);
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
                if (chapter.Version != task.ChapterVersion || chapter.FinalText is not null || chapter.Status == ChapterStatus.Finalized)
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
                RequestId = task.RequestId,
                ExpectedChapterVersion = chapterVersion,
                Options = options,
                ContinuitySourcePolicy = formal is not null ? NativeFirstCaseApproval.Policy : selected is not null ? ChapterContract.ApprovedCh2Predecessor
                    : approved is not null ? ChapterContract.BlankFirstChapter : null,
                UsesApprovedFirstChapterProjection = approved is not null,
                ApprovedCh2PredecessorText = chosen?.Text,
                Contract = formal is not null ? formal.WriterContract(formalChapter!) : selected is not null ? selected.WriterContract(chosen!) : approved?.WriterContract(),
                CheckApprovedFirstChapterTargetAsync = formal is not null ? FormalFresh : fresh,
                Trace = trace,
                RecoveryWriterInstruction = recovery?.Instruction,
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

            if (ordinary)
            {
                // Planning may call a provider before the writer step. Persist the dispatch
                // boundary before entering the pipeline, so a crash cannot reopen admission.
                trace.ModelDispatchStarted = true;
                await tasks.SaveTraceAsync(task.Id, trace, ct);
            }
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
        catch (LocalDotHoldException)
        {
            return await FailAsync(task, trace, "LOCAL_DOT_HOLD", "仅核查同一原任务，不要重新提交。", result);
        }
        catch (ProtectedBlankPhysicalHoldException) when (approved is not null)
        {
            physicalHold = true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!await DraftWasSavedAsync(task, protectedRun))
                return await FailAsync(task, trace, stoppingToken.IsCancellationRequested ? ChapterDraftTracker.UnconfirmedReceipt : ChapterDraftTracker.ExpiredReceipt,
                    ChapterDraftTracker.UnconfirmedReceiptMessage, result);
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

        // Generic generation statistics are optional and copy up to 500 characters of a draft.
        // In the private same-task lane, the existing trace/receipt is the required audit, not that shared copy.
        var privateTelemetry = LocalDotPhases.Enabled || task.Provider == LocalDotPhases.Provider;
        if (privateTelemetry && result is not null)
        {
            try
            {
                if (!LocalDotPhases.Enabled || task.Provider != LocalDotPhases.Provider ||
                    LocalDotPhases.ReadScope() is not { } statsScope ||
                    task.UserId != statsScope.Owner || task.StoryProjectId != statsScope.Project ||
                    task.ChapterId != statsScope.Chapter || task.ChapterVersion != statsScope.Version ||
                    result.TaskId != task.Id || result.ExpectedChapterVersion != statsScope.Version ||
                    result.Contract is not { } statsContract || statsContract.ProjectId != statsScope.Project ||
                    statsContract.ChapterId != statsScope.Chapter || statsContract.OutlineId != statsScope.Outline ||
                    statsContract.ChapterNumber != statsScope.Number)
                    throw new LocalDotHoldException();
            }
            catch (LocalDotHoldException)
            {
                return await FailAsync(task, trace, "LOCAL_DOT_HOLD", "仅核查同一原任务，不要重新提交。", result);
            }
        }

        // 草稿与任务标记在同一次章节保存中写入。若此处进程退出，恢复器可据此确认成功。
        await FinishWithTraceAsync(task, trace, null, null, postProcessingPending: !skipEnqueue && !syntheticRetry);
        await PublishAsync(task, CancellationToken.None);
        if (result is { DraftText: { } text } && !skipEnqueue && !syntheticRetry)
        {
            try
            {
                if(formalRequired)
                    BackgroundJob.Enqueue<ChapterDraftPostProcessingJob>(
                       job=>job.ExecuteNativeFirstCaseAsync(projectId,chapterId,task.Id,text,task.UserId,CancellationToken.None));
                else BackgroundJob.Enqueue<ChapterDraftPostProcessingJob>(
                    job => job.ExecuteAsync(projectId, chapterId, task.Id, text, task.UserId, CancellationToken.None));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not enqueue chapter post-processing");
                await tasks.FinishPostProcessingAsync(task.Id, "草稿已保存，后处理未能入队。", CancellationToken.None);
                await PublishAsync(task, CancellationToken.None);
            }
        }
        else if (result is null && !skipEnqueue && !syntheticRetry)
        {
            await tasks.FinishPostProcessingAsync(task.Id, "草稿已保存，后处理未启动。", CancellationToken.None);
            await PublishAsync(task, CancellationToken.None);
        }
        if (result is not null)
        {
            if (privateTelemetry)
                logger.LogInformation("Private Dot task {TaskId}: canonical draft trace and receipts retained; no shared manuscript statistics copy.", task.Id);
            else
                await LogGenerationAsync(projectId, result);
        }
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
        if (task.TaskType == BackgroundTaskType.ChapterDraftGeneration && trace.WriterRequested &&
            code is "PIPELINE_ERROR" or "MODEL_ERROR" or "TRACE_SAVE_FAILED")
        {
            code = ChapterDraftTracker.UnconfirmedReceipt;
            reason = ChapterDraftTracker.UnconfirmedReceiptMessage;
        }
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

    private async Task<bool> LocalReady(LocalDotPhases.Scope local, BackgroundTaskRecord task, CancellationToken ct, bool requireSourcePin = false)
    {
        var chapter = await tasks.ReadChapterAsync(local.Project, local.Chapter, ct);
        if (!await db.StoryOutlines.AsNoTracking().AnyAsync(o => o.Id == local.Outline && o.StoryProjectId == local.Project &&
            o.PreviousOutlineId == null && o.SourceNovelId == null && o.Mode == GenerationMode.Original, ct)
            || !await db.StoryProjects.AsNoTracking().AnyAsync(p => p.Id == local.Project && p.UserId == local.Owner, ct))
            return false;
        var before = await db.Chapters.AsNoTracking().Where(c => c.StoryProjectId == local.Project && c.StoryOutlineId == local.Outline
            && c.Number < local.Number).OrderBy(c => c.Number).ToListAsync(ct);
        if (before.Count != local.Number - 1) return false;
        for (var i = 0; i < before.Count; i++)
        {
            var p = before[i];
            if (p.Number != i + 1 || p.Status != ChapterStatus.Finalized || string.IsNullOrWhiteSpace(p.FinalText)
                || p.FinalText != p.DraftText || p.LastDraftTaskId is not { } picked || !await db.BackgroundTasks.AsNoTracking().AnyAsync(
                    x => x.Id == picked && x.UserId == local.Owner && x.StoryProjectId == local.Project && x.ChapterId == p.Id &&
                    x.Provider == LocalDotPhases.Provider && x.TaskType == BackgroundTaskType.ChapterDraftGeneration &&
                    x.Status == BackgroundTaskStatus.Completed && !x.PostProcessingPending && x.PostProcessingWarning == null, ct)
                || !await StagedDerivedPublication.IsSelectedAsync(db, local.Owner, local.Project, local.Outline, p.Id, ct))
                return false;
        }
        if (await db.Chapters.AsNoTracking().AnyAsync(c => c.StoryProjectId == local.Project &&
            (c.StoryOutlineId != local.Outline || c.Number > local.Number), ct) ||
            requireSourcePin && !await StagedDerivedPublication.CheckPinnedSourcesAsync(db, local.Owner, local.Project,
                local.Outline, local.Chapter, local.Number, local.Version, task.Id, ct))
            return false;
        return DateTimeOffset.UtcNow < local.Expires && chapter is not null && LocalDotPhases.Matches(local, chapter, task.UserId)
            && task.StoryProjectId == local.Project && task.ChapterId == local.Chapter && task.ChapterVersion == local.Version
            && await db.BackgroundTasks.AsNoTracking().AnyAsync(t => t.Id == task.Id
                && t.RequestId == task.RequestId && t.Provider == LocalDotPhases.Provider && t.Status == BackgroundTaskStatus.Running, ct);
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
        "SelectedSourceEvidence" => ("正在核对前章出处", 85),
        "Commit" => ("正在保存草稿", 95),
        _ => ("正在准备章节上下文", 15),
    };
}
