using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Hangfire;

/// <summary>
/// 后台恢复器：定时扫描租约已过期的批次，自动收敛孤儿任务。
/// - 扫描间隔：60 秒。
/// - 若 RecoveryCount &lt; MaxRecovery（1），则重新入队（Recovering → Running）。
/// - 超过上限则直接标记 Failed。
/// - 使用 DbContext 中的乐观并发（RowVersion）防止与执行器并发覆盖。
/// </summary>
public sealed class BatchDraftRecoveryService : BackgroundService
{
    private const int MaxRecoveryCount = 5; // RE S4-4: 从 2 提高至 5，避免短暂抖动导致批量任务过早标记失败
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(60);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBackgroundJobClient _hangfire;
    private readonly ILogger<BatchDraftRecoveryService> _logger;

    public BatchDraftRecoveryService(
        IServiceScopeFactory scopeFactory,
        IBackgroundJobClient hangfire,
        ILogger<BatchDraftRecoveryService> logger)
    {
        _scopeFactory = scopeFactory;
        _hangfire = hangfire;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 延迟启动，避免与 API 初始化并发
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ScanAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[BatchDraftRecovery] Scan failed");
            }

            await Task.Delay(ScanInterval, stoppingToken);
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MuseSpaceDbContext>();

        var now = DateTime.UtcNow;
        var expired = await db.ChapterBatchDraftRuns
            .Where(r =>
                (r.Status == ChapterBatchDraftStatus.Running ||
                 r.Status == ChapterBatchDraftStatus.Recovering) &&
                r.LeaseExpiresAt != null &&
                r.LeaseExpiresAt < now)
            .ToListAsync(ct);

        if (expired.Count == 0) return;

        _logger.LogInformation("[BatchDraftRecovery] Found {Count} expired-lease runs", expired.Count);

        foreach (var run in expired)
        {
            try
            {
                await RecoverRunAsync(db, run, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // 另一个执行器刚好续约了，忽略本次，下轮再检查
                _logger.LogInformation(
                    "[BatchDraftRecovery] Concurrency skip for run {RunId} (likely renewed by live worker)",
                    run.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[BatchDraftRecovery] Error recovering run {RunId}", run.Id);
            }
        }
    }

    private async Task RecoverRunAsync(MuseSpaceDbContext db, ChapterBatchDraftRun run, CancellationToken ct)
    {
        db.ChapterBatchDraftRuns.Attach(run);

        if (run.RecoveryCount < MaxRecoveryCount)
        {
            _logger.LogWarning(
                "[BatchDraftRecovery] Run {RunId} lease expired (owner={Owner}), attempt recovery #{Attempt}",
                run.Id, run.LeaseOwner, run.RecoveryCount + 1);

            run.Status = ChapterBatchDraftStatus.Recovering;
            run.RecoveryCount++;
            run.LeaseOwner = null;
            run.LeaseExpiresAt = null;
            run.LastHeartbeatAt = null;
            run.CurrentStage = BatchDraftStage.Queued;

            await db.SaveChangesAsync(ct);

            // 重新入队（Job 内部会跳过已完成章节的 RunItem）
            var jobId = _hangfire.Enqueue<BatchChapterDraftJob>(j => j.ExecuteAsync(run.Id));
            run.ExecutionJobId = jobId;
            await db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "[BatchDraftRecovery] Run {RunId} re-enqueued as job {JobId}",
                run.Id, jobId);
        }
        else
        {
            _logger.LogWarning(
                "[BatchDraftRecovery] Run {RunId} exceeded max recovery count ({Max}), marking Failed",
                run.Id, MaxRecoveryCount);

            run.Status = ChapterBatchDraftStatus.Failed;
            run.ErrorMessage = $"任务执行器失联（已尝试恢复 {run.RecoveryCount} 次），最终标记为失败";
            run.FinishedAt = DateTime.UtcNow;
            run.LeaseOwner = null;
            run.LeaseExpiresAt = null;
            run.CurrentStage = null;

            await db.SaveChangesAsync(ct);
        }
    }
}
