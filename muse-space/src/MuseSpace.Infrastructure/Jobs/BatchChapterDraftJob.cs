using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Features;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// Hangfire Job：批量生成章节草稿（顺序串行）。
/// - 默认上限 5 章，硬上限 10 章（由 Controller 校验）。
/// - 单章 15 分钟超时（含后处理）。
/// - 单章失败不中断后续；记录到 FailedChapterIds[]。
/// - CancelRequested 在每章开始前检查；运行中的章节做完后才停止后续。
/// - AutoFillPlan=true 时，每章先调 ChapterAutoPlanJob（如该章计划字段为空），再生成草稿。
/// - 草稿成功后同步执行后处理（事件抽取/事实抽取/伏笔追踪/角色一致性/文风一致性），
///   确保下一章生成时能读到前序章节的完整上下文资产。
/// - 不并发：避免 LLM 速率限制 + 第 N 章生成依赖第 N-1 章已写入。
/// - 每个执行阶段刷新心跳，BatchDraftRecoveryService 据此判断是否失联。
/// </summary>
public sealed class BatchChapterDraftJob
{
    /// <summary>单章超时（计划+草稿+后处理共用）。</summary>
    private static readonly TimeSpan SingleChapterTimeout = TimeSpan.FromMinutes(15);

    /// <summary>租约有效期：每次心跳将租约延长到当前时间 + 此值。</summary>
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(15);

    private readonly ChapterDraftJob _chapterDraftJob;
    private readonly ChapterAutoPlanJob _autoPlanJob;
    private readonly ChapterEventExtractionJob _eventExtractionJob;
    private readonly CanonFactExtractionJob _factExtractionJob;
    private readonly PlotThreadTrackingJob _plotThreadJob;
    private readonly CharacterConsistencyCheckJob _characterConsistencyJob;
    private readonly StyleConsistencyCheckJob _styleConsistencyJob;
    private readonly IFeatureFlagService _featureFlags;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly ITaskProgressService _taskProgress;
    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<BatchChapterDraftJob> _logger;

    private const string TaskType = "chapter-batch-draft";

    private static string BuildLeaseOwner()
        => $"{Environment.MachineName}:{Environment.ProcessId}";

    public BatchChapterDraftJob(
        ChapterDraftJob chapterDraftJob,
        ChapterAutoPlanJob autoPlanJob,
        ChapterEventExtractionJob eventExtractionJob,
        CanonFactExtractionJob factExtractionJob,
        PlotThreadTrackingJob plotThreadJob,
        CharacterConsistencyCheckJob characterConsistencyJob,
        StyleConsistencyCheckJob styleConsistencyJob,
        IFeatureFlagService featureFlags,
        IAgentProgressNotifier progressNotifier,
        ITaskProgressService taskProgress,
        MuseSpaceDbContext db,
        ILogger<BatchChapterDraftJob> logger)
    {
        _chapterDraftJob = chapterDraftJob;
        _autoPlanJob = autoPlanJob;
        _eventExtractionJob = eventExtractionJob;
        _factExtractionJob = factExtractionJob;
        _plotThreadJob = plotThreadJob;
        _characterConsistencyJob = characterConsistencyJob;
        _styleConsistencyJob = styleConsistencyJob;
        _featureFlags = featureFlags;
        _progressNotifier = progressNotifier;
        _taskProgress = taskProgress;
        _db = db;
        _logger = logger;
    }

    public async Task ExecuteAsync(Guid runId)
    {
        var run = await _db.ChapterBatchDraftRuns.FirstOrDefaultAsync(r => r.Id == runId);
        if (run is null)
        {
            _logger.LogWarning("[BatchChapterDraft] Run not found: {RunId}", runId);
            return;
        }

        // 早退：Cancel 接口已将状态置为 Cancelled，Job 无需执行
        if (run.CancelRequested)
        {
            run.Status = ChapterBatchDraftStatus.Cancelled;
            run.FinishedAt ??= DateTime.UtcNow;
            run.LeaseOwner = null;
            run.LeaseExpiresAt = null;
            await _db.SaveChangesAsync();
            return;
        }

        // 总开关检查
        var enabled = await _featureFlags.IsEnabledAsync(FeatureFlagKeys.BatchDraftEnabled, defaultValue: true);
        if (!enabled)
        {
            run.Status = ChapterBatchDraftStatus.Failed;
            run.ErrorMessage = "批量生成功能已被关闭（FeatureFlag: batch-draft-enabled）";
            run.FinishedAt = DateTime.UtcNow;
            run.LeaseOwner = null;
            run.LeaseExpiresAt = null;
            await _db.SaveChangesAsync();
            await _progressNotifier.NotifyFailedAsync(run.StoryProjectId, TaskType, run.ErrorMessage);
            return;
        }

        // 获取租约并标记 Running
        var leaseOwner = BuildLeaseOwner();
        run.Status = ChapterBatchDraftStatus.Running;
        run.StartedAt ??= DateTime.UtcNow;
        run.LeaseOwner = leaseOwner;
        run.LeaseExpiresAt = DateTime.UtcNow + LeaseDuration;
        run.LastHeartbeatAt = DateTime.UtcNow;
        run.CurrentStage = BatchDraftStage.Preparing;
        await _db.SaveChangesAsync();
        await _progressNotifier.NotifyStartedAsync(run.StoryProjectId, TaskType);

        var bgTaskId = await _taskProgress.StartAsync(
            run.UserId, run.StoryProjectId, BackgroundTaskType.BatchDraftGeneration,
            $"批量生成草稿（{run.FromNumber}–{run.ToNumber}章）");

        var chapters = await _db.Chapters
            .AsNoTracking()
            .Where(c => c.StoryProjectId == run.StoryProjectId
                     && c.StoryOutlineId == run.StoryOutlineId
                     && c.Number >= run.FromNumber
                     && c.Number <= run.ToNumber)
            .OrderBy(c => c.Number)
            .ToListAsync();

        run.TotalCount = chapters.Count;
        await _db.SaveChangesAsync();

        if (chapters.Count == 0)
        {
            run.Status = ChapterBatchDraftStatus.Failed;
            run.ErrorMessage = "范围内没有章节";
            run.FinishedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await _progressNotifier.NotifyFailedAsync(run.StoryProjectId, TaskType, run.ErrorMessage);
            return;
        }

        using var batchCts = new CancellationTokenSource();

        try
        {
            foreach (var chapter in chapters)
            {
                // 重新加载 run 以读取最新 CancelRequested
                await _db.Entry(run).ReloadAsync();
                if (run.CancelRequested) break;

                if (run.SkipChaptersWithDraft && !string.IsNullOrWhiteSpace(chapter.DraftText))
                {
                    // 标记跳过的 RunItem
                    var skipItem = await _db.ChapterBatchDraftRunItems
                        .FirstOrDefaultAsync(i => i.RunId == run.Id && i.ChapterId == chapter.Id);
                    if (skipItem != null)
                    {
                        skipItem.Status = ChapterBatchItemStatus.Skipped;
                        skipItem.StartedAt = DateTime.UtcNow;
                        skipItem.FinishedAt = DateTime.UtcNow;
                    }
                    run.SkippedCount++;
                    await _db.SaveChangesAsync();
                    continue;
                }

                run.CurrentChapterId = chapter.Id;
                await _db.SaveChangesAsync();

                using var singleCts = CancellationTokenSource.CreateLinkedTokenSource(batchCts.Token);
                singleCts.CancelAfter(SingleChapterTimeout);

                try
                {
                var chapterLabel = $"第 {chapter.Number} 章（{run.CompletedCount + run.FailedCount + run.SkippedCount + 1}/{run.TotalCount}）";

                    // 定位 RunItem（允许不存在，容错）
                    var runItem = await _db.ChapterBatchDraftRunItems
                        .FirstOrDefaultAsync(i => i.RunId == run.Id && i.ChapterId == chapter.Id);
                    if (runItem != null)
                    {
                        runItem.Status = ChapterBatchItemStatus.Planning;
                        runItem.StartedAt = DateTime.UtcNow;
                    }

                    // 步骤 1：自动填充写作计划（仅当 AutoFillPlan=true 且该章无计划字段时）
                    if (run.AutoFillPlan)
                    {
                        var needsPlan = string.IsNullOrWhiteSpace(chapter.Conflict)
                            && string.IsNullOrWhiteSpace(chapter.EmotionCurve)
                            && (chapter.KeyCharacterIds is null || chapter.KeyCharacterIds.Count == 0)
                            && (chapter.MustIncludePoints is null || chapter.MustIncludePoints.Count == 0);

                        if (needsPlan)
                        {
                            await _taskProgress.ReportProgressAsync(bgTaskId,
                                CalcPercent(run),
                                $"{chapterLabel}：正在自动填充写作计划…");

                            run.CurrentStage = BatchDraftStage.AutoPlanning;
                            await RefreshHeartbeatAsync(run);

                            _logger.LogInformation("[BatchChapterDraft] AutoPlan for chapter {Id}", chapter.Id);
                            await _autoPlanJob.ExecuteAsync(run.StoryProjectId, chapter.Id, run.UserId);

                            // 重新加载章节，确保草稿生成时能读到最新计划字段
                            var planned = await _db.Chapters.AsNoTracking()
                                .FirstOrDefaultAsync(c => c.Id == chapter.Id);
                            if (planned is not null)
                            {
                                chapter.Conflict = planned.Conflict;
                                chapter.EmotionCurve = planned.EmotionCurve;
                                chapter.KeyCharacterIds = planned.KeyCharacterIds;
                                chapter.MustIncludePoints = planned.MustIncludePoints;
                            }
                        }
                        else
                        {
                            _logger.LogInformation("[BatchChapterDraft] Chapter {Id} already has plan, skipping AutoPlan", chapter.Id);
                        }
                    }

                    // 步骤 2：生成草稿
                    await _taskProgress.ReportProgressAsync(bgTaskId,
                        CalcPercent(run),
                        $"{chapterLabel}：正在生成草稿…");

                    if (runItem != null) runItem.Status = ChapterBatchItemStatus.Drafting;
                    run.CurrentStage = BatchDraftStage.Drafting;
                    await RefreshHeartbeatAsync(run, runItem);

                    // 直接同步调用 ChapterDraftJob，不入队（保证顺序）；skipEnqueue=true 避免后处理被重复入队
                    var draftSucceeded = await _chapterDraftJob.ExecuteBatchAsync(
                        run.StoryProjectId, chapter.Id, run.UserId, singleCts.Token);
                    if (!draftSucceeded) singleCts.Token.ThrowIfCancellationRequested();

                    var refreshed = draftSucceeded
                        ? await _db.Chapters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == chapter.Id)
                        : null;
                    if (string.IsNullOrWhiteSpace(refreshed?.DraftText))
                    {
                        if (runItem != null)
                        {
                            runItem.Status = ChapterBatchItemStatus.Failed;
                            runItem.FinishedAt = DateTime.UtcNow;
                            runItem.ErrorMessage = await _db.BackgroundTasks.AsNoTracking()
                                .Where(t => t.ChapterId == chapter.Id
                                    && t.TaskType == BackgroundTaskType.ChapterDraftGeneration)
                                .OrderByDescending(t => t.CreatedAt)
                                .Select(t => t.ErrorMessage)
                                .FirstOrDefaultAsync() ?? "草稿生成失败或本章已有生成任务。";
                        }
                        run.FailedCount++;
                        run.FailedChapterIds.Add(chapter.Id);
                        continue;
                    }

                    // 步骤 3：同步后处理 — 确保下一章生成时能读到本章的上下文资产
                    var draftText = refreshed.DraftText;
                    var postProcessFailed = false;

                    if (runItem != null) runItem.Status = ChapterBatchItemStatus.PostProcessing;
                    run.CurrentStage = BatchDraftStage.EventExtraction;
                    await RefreshHeartbeatAsync(run, runItem);

                    // 3a. 提取章节事件（阻断）
                    await _taskProgress.ReportProgressAsync(bgTaskId, CalcPercent(run),
                        $"{chapterLabel}：正在提取章节事件…");
                    var eventOk = await _eventExtractionJob.ExecuteAsync(run.StoryProjectId, chapter.Id, run.UserId);
                    if (!eventOk)
                    {
                        _logger.LogWarning("[BatchChapterDraft] ChapterEventExtraction failed for chapter {Id}", chapter.Id);
                        postProcessFailed = true;
                    }

                    // 3b. 抽取正典事实（阻断）
                    if (!postProcessFailed)
                    {
                        run.CurrentStage = BatchDraftStage.FactExtraction;
                        await RefreshHeartbeatAsync(run, runItem);
                        await _taskProgress.ReportProgressAsync(bgTaskId, CalcPercent(run),
                            $"{chapterLabel}：正在抽取正典事实…");
                        var factOk = await _factExtractionJob.ExecuteAsync(run.StoryProjectId, chapter.Id, run.UserId);
                        if (!factOk)
                        {
                            _logger.LogWarning("[BatchChapterDraft] CanonFactExtraction failed for chapter {Id}", chapter.Id);
                            postProcessFailed = true;
                        }
                    }

                    // 3c. 追踪伏笔线索（阻断）
                    if (!postProcessFailed)
                    {
                        run.CurrentStage = BatchDraftStage.PlotTracking;
                        await RefreshHeartbeatAsync(run, runItem);
                        await _taskProgress.ReportProgressAsync(bgTaskId, CalcPercent(run),
                            $"{chapterLabel}：正在追踪伏笔线索…");
                        var plotOk = await _plotThreadJob.ExecuteAsync(run.StoryProjectId, chapter.Id, run.UserId);
                        if (!plotOk)
                        {
                            _logger.LogWarning("[BatchChapterDraft] PlotThreadTracking failed for chapter {Id}", chapter.Id);
                            postProcessFailed = true;
                        }
                    }

                    // 3d. 检查角色一致性（阻断）
                    if (!postProcessFailed)
                    {
                        run.CurrentStage = BatchDraftStage.CharacterCheck;
                        await RefreshHeartbeatAsync(run, runItem);
                        await _taskProgress.ReportProgressAsync(bgTaskId, CalcPercent(run),
                            $"{chapterLabel}：正在检查角色一致性…");
                        var charOk = await _characterConsistencyJob.ExecuteAsync(run.StoryProjectId, draftText, run.UserId);
                        if (!charOk)
                        {
                            _logger.LogWarning("[BatchChapterDraft] CharacterConsistencyCheck failed for chapter {Id}", chapter.Id);
                            postProcessFailed = true;
                        }
                    }

                    // 3e. 检查文风一致性（仅警告，不阻断）
                    run.CurrentStage = BatchDraftStage.StyleCheck;
                    await RefreshHeartbeatAsync(run, runItem);
                    await _taskProgress.ReportProgressAsync(bgTaskId, CalcPercent(run),
                        $"{chapterLabel}：正在检查文风一致性…");
                    var styleOk = await _styleConsistencyJob.ExecuteAsync(run.StoryProjectId, chapter.Id, draftText, run.UserId);
                    if (!styleOk)
                    {
                        _logger.LogWarning("[BatchChapterDraft] StyleConsistencyCheck failed for chapter {Id}, continuing", chapter.Id);
                    }

                    // 后处理结果判定
                    if (postProcessFailed)
                    {
                        if (runItem != null)
                        {
                            runItem.Status = ChapterBatchItemStatus.Failed;
                            runItem.FinishedAt = DateTime.UtcNow;
                            runItem.ErrorMessage = "后处理失败";
                        }
                        run.FailedCount++;
                        run.FailedChapterIds.Add(chapter.Id);
                    }
                    else
                    {
                        if (runItem != null)
                        {
                            runItem.Status = ChapterBatchItemStatus.Completed;
                            runItem.FinishedAt = DateTime.UtcNow;
                        }
                        run.CompletedCount++;
                    }
                }
                catch (OperationCanceledException) when (singleCts.IsCancellationRequested)
                {
                    _logger.LogWarning("[BatchChapterDraft] Chapter {ChapterId} timed out", chapter.Id);
                    var timedOutItem = await _db.ChapterBatchDraftRunItems
                        .FirstOrDefaultAsync(i => i.RunId == run.Id && i.ChapterId == chapter.Id);
                    if (timedOutItem != null)
                    {
                        timedOutItem.Status = ChapterBatchItemStatus.Failed;
                        timedOutItem.FinishedAt = DateTime.UtcNow;
                        timedOutItem.ErrorMessage = "单章超时";
                    }
                    run.FailedCount++;
                    run.FailedChapterIds.Add(chapter.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[BatchChapterDraft] Chapter {ChapterId} unexpected error", chapter.Id);
                    var errorItem = await _db.ChapterBatchDraftRunItems
                        .FirstOrDefaultAsync(i => i.RunId == run.Id && i.ChapterId == chapter.Id);
                    if (errorItem != null)
                    {
                        errorItem.Status = ChapterBatchItemStatus.Failed;
                        errorItem.FinishedAt = DateTime.UtcNow;
                        errorItem.ErrorMessage = ex.Message[..Math.Min(ex.Message.Length, 200)];
                    }
                    run.FailedCount++;
                    run.FailedChapterIds.Add(chapter.Id);
                }
                finally
                {
                    // 先清除所有非 run、非 RunItem 实体的追踪状态，防止内部 Job 遗留的 Modified 实体
                    // 在 SaveChangesAsync 时触发 0-rows-affected 并发异常
                    foreach (var entry in _db.ChangeTracker.Entries()
                                 .Where(e => e.Entity != run && e.Entity is not ChapterBatchDraftRunItem)
                                 .ToList())
                    {
                        entry.State = EntityState.Detached;
                    }
                    // 保存 run 计数更新 + runItem 最终状态（Completed/Failed）
                    await _db.SaveChangesAsync();
                    // 清除 RunItem，下一章迭代重新从 DB 加载
                    foreach (var entry in _db.ChangeTracker.Entries()
                                 .Where(e => e.Entity is ChapterBatchDraftRunItem)
                                 .ToList())
                    {
                        entry.State = EntityState.Detached;
                    }
                    if (run.TotalCount > 0)
                    {
                        var pct = (run.CompletedCount + run.FailedCount + run.SkippedCount) * 100 / run.TotalCount;
                        await _taskProgress.ReportProgressAsync(bgTaskId, pct,
                            $"已完成 {run.CompletedCount}/{run.TotalCount} 章");
                    }
                }
            }

            // 收尾状态
            // 注意：不使用 ReloadAsync 以防止覆盖内存中已累加的 CompletedCount/FailedCount/SkippedCount。
            // finally 块已在每章结束时持久化计数，此处只需补充检查一次最新 CancelRequested。
            var latestCancelRequested = await _db.ChapterBatchDraftRuns
                .AsNoTracking()
                .Where(r => r.Id == run.Id)
                .Select(r => r.CancelRequested)
                .FirstOrDefaultAsync();
            run.CurrentChapterId = null;
            run.FinishedAt = DateTime.UtcNow;
            run.CurrentStage = BatchDraftStage.Finishing;
            run.LeaseOwner = null;
            run.LeaseExpiresAt = null;

            if (latestCancelRequested)
            {
                run.Status = ChapterBatchDraftStatus.Cancelled;
            }
            else if (run.FailedCount > 0 && run.CompletedCount > 0)
            {
                run.Status = ChapterBatchDraftStatus.PartiallyFailed;
            }
            else if (run.FailedCount > 0)
            {
                run.Status = ChapterBatchDraftStatus.Failed;
                run.ErrorMessage ??= "全部章节生成失败";
            }
            else
            {
                run.Status = ChapterBatchDraftStatus.Completed;
            }

            await _db.SaveChangesAsync();

            var summary = run.Status switch
            {
                ChapterBatchDraftStatus.Completed =>
                    $"批量生成完成：{run.CompletedCount}/{run.TotalCount}",
                ChapterBatchDraftStatus.PartiallyFailed =>
                    $"批量生成部分完成：成功 {run.CompletedCount}，失败 {run.FailedCount}",
                ChapterBatchDraftStatus.Cancelled =>
                    $"已中止：成功 {run.CompletedCount}/{run.TotalCount}",
                _ => $"批量生成失败：{run.ErrorMessage}",
            };

            if (run.Status == ChapterBatchDraftStatus.Completed
                || run.Status == ChapterBatchDraftStatus.PartiallyFailed
                || run.Status == ChapterBatchDraftStatus.Cancelled)
            {
                await _progressNotifier.NotifyDoneAsync(run.StoryProjectId, TaskType, summary);
                await _taskProgress.CompleteAsync(bgTaskId, summary);
            }
            else
            {
                await _progressNotifier.NotifyFailedAsync(run.StoryProjectId, TaskType, summary);
                await _taskProgress.FailAsync(bgTaskId, summary);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BatchChapterDraft] Unexpected batch-level error");

            // 清除所有非 run 实体的追踪状态，防止并发冲突导致二次异常
            foreach (var entry in _db.ChangeTracker.Entries()
                         .Where(e => e.Entity != run)
                         .ToList())
            {
                entry.State = EntityState.Detached;
            }

            try { await _db.Entry(run).ReloadAsync(); } catch { /* ignore */ }

            run.Status = ChapterBatchDraftStatus.Failed;
            run.ErrorMessage = ex.Message;
            run.FinishedAt = DateTime.UtcNow;
            run.CurrentChapterId = null;
            run.CurrentStage = null;
            run.LeaseOwner = null;
            run.LeaseExpiresAt = null;

            try { await _db.SaveChangesAsync(); }
            catch (Exception saveEx)
            {
                _logger.LogError(saveEx, "[BatchChapterDraft] Failed to persist error state for run {RunId}", run.Id);
            }

            await _progressNotifier.NotifyFailedAsync(run.StoryProjectId, TaskType, "批量生成发生意外错误");
            await _taskProgress.FailAsync(bgTaskId, ex.Message);
        }
    }

    /// <summary>刷新心跳和租约（每个子阶段切换时调用）。</summary>
    private async Task RefreshHeartbeatAsync(ChapterBatchDraftRun run, ChapterBatchDraftRunItem? item = null)
    {
        var now = DateTime.UtcNow;
        run.LastHeartbeatAt = now;
        run.LastProgressAt = now;
        run.LeaseExpiresAt = now + LeaseDuration;
        // 分离所有非 run/item 实体，防止意外 SaveChanges 带出脏状态
        foreach (var entry in _db.ChangeTracker.Entries()
                     .Where(e => e.Entity != run && e.Entity != item)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }
        await _db.SaveChangesAsync();
    }

    /// <summary>基于当前完成/失败/跳过数计算粗略进度百分比（0-95，保留 100 给完成时）。</summary>
    private static int CalcPercent(ChapterBatchDraftRun run)
    {
        if (run.TotalCount <= 0) return 0;
        var done = run.CompletedCount + run.FailedCount + run.SkippedCount;
        return Math.Min(95, done * 100 / run.TotalCount);
    }
}
