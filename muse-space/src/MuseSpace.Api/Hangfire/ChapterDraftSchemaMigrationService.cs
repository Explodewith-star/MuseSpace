using Microsoft.EntityFrameworkCore;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Hangfire;

public sealed class ChapterDraftSchemaMigrationService(
    IServiceScopeFactory scopeFactory,
    ILogger<ChapterDraftSchemaMigrationService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MuseSpaceDbContext>();
        var runner = new SchemaMigrationRunner(db, logger);
        await runner.RunOnceAsync(ChapterDraftTrackingSchema.Version, async (context, ct) =>
        {
            await context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(hashtext('musespace.chapter_draft_tracking_v1'))", ct);
            await context.Database.ExecuteSqlRawAsync(ChapterDraftTrackingSchema.UpSql, ct);
        }, cancellationToken);
        await runner.RunOnceAsync(ChapterMemoryTextProvenanceSchema.Version, async (context, ct) =>
        {
            await context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(hashtext('musespace.chapter_memory_text_provenance_v1'))", ct);
            await context.Database.ExecuteSqlRawAsync(ChapterMemoryTextProvenanceSchema.UpSql, ct);
        }, cancellationToken);
        await runner.RunOnceAsync(ChapterDraftTraceSchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(ChapterDraftTraceSchema.UpSql, ct),
            cancellationToken, ChapterDraftTraceSchema.LockSql);
        await runner.RunOnceAsync(DraftOutputSchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(DraftOutputSchema.UpSql, ct),
            cancellationToken, DraftOutputSchema.LockSql);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
