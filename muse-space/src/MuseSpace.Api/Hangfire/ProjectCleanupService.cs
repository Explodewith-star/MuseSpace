using System.Globalization;
using Hangfire;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Abstractions.Storage;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Hangfire;

public sealed class ProjectCleanupService(
    IServiceScopeFactory scopeFactory,
    ILogger<ProjectCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MuseSpaceDbContext>();
                await CleanJobsAsync(db, scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>(), stoppingToken);
                var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
                await CleanFilesAsync(db, storage, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Project cleanup pass failed and will retry");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CleanFilesAsync(MuseSpaceDbContext db, IStorageService storage, CancellationToken ct)
    {
        var storageId = storage.StorageId;
        var legacyFiles = await db.Database.SqlQueryRaw<PendingFile>("""
            SELECT "NovelId", "FileKey" FROM public.novel_file_cleanup WHERE "StorageId" IS NULL
            """).ToListAsync(ct);
        foreach (var file in legacyFiles)
        {
            if (!IsRawFileKey(file.FileKey) || !await storage.ExistsAsync(file.FileKey, ct))
                continue;

            // Record the volume before touching the file. A restart after
            // deletion can then acknowledge cleanup even if the file is gone.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.novel_file_cleanup SET "StorageId" = {storageId}
                WHERE "NovelId" = {file.NovelId} AND "StorageId" IS NULL
                """, ct);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var files = await db.Database.SqlQuery<PendingFile>($"""
            SELECT "NovelId", "FileKey" FROM public.novel_file_cleanup
            WHERE "StorageId" = {storageId} AND "NextAttemptAt" <= now()
            ORDER BY "NextAttemptAt", "NovelId" LIMIT 100 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);

        foreach (var file in files)
        {
            if (await TryCleanFileAsync(db, storage, file, ct))
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""DELETE FROM public.novel_file_cleanup WHERE "NovelId" = {file.NovelId}""", ct);
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE public.novel_file_cleanup
                    SET "NextAttemptAt" = now() + interval '5 minutes' WHERE "NovelId" = {file.NovelId}
                    """, ct);
            }
        }
        await transaction.CommitAsync(ct);
    }

    private async Task<bool> TryCleanFileAsync(
        MuseSpaceDbContext db, IStorageService storage, PendingFile file, CancellationToken ct)
    {
        if (await db.Novels.AnyAsync(novel => novel.FileKey == file.FileKey, ct))
            return true;

        try
        {
            if (!IsRawFileKey(file.FileKey))
                throw new ArgumentException("File cleanup requires a key inside raw/.");
            await storage.DeleteAsync(file.FileKey, ct);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(ex, "Could not remove original file for deleted novel {NovelId}", file.NovelId);
            return false;
        }
    }

    private static bool IsRawFileKey(string key) =>
        key.StartsWith("raw/", StringComparison.Ordinal)
        && key.Split('/', '\\').All(part => part is not ("" or "." or ".."));

    private async Task CleanJobsAsync(MuseSpaceDbContext db, IBackgroundJobClient client, CancellationToken ct)
    {
        var jobs = await ProjectJobOwnershipFilter.Query(db)
            .OrderBy(job => job.Id).Take(100).ToListAsync(ct);

        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                client.ChangeState(job.Id.ToString(CultureInfo.InvariantCulture),
                    new DeletedState { Reason = ProjectJobOwnershipFilter.CleanupReason }, job.State);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not expire orphaned job {JobId}", job.Id);
            }
        }
    }

    private sealed class PendingFile
    {
        public Guid NovelId { get; set; }
        public string FileKey { get; set; } = string.Empty;
    }
}
