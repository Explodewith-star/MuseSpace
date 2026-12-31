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
        await runner.RunOnceAsync(AuthorRecoverySchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(AuthorRecoverySchema.UpSql, ct),
            cancellationToken, AuthorRecoverySchema.LockSql);
        await runner.RunOnceAsync(ProductionReadinessSchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(ProductionReadinessSchema.UpSql, ct),
            cancellationToken, ProductionReadinessSchema.LockSql);
        await runner.RunOnceAsync(IterationP0Schema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(IterationP0Schema.UpSql, ct),
            cancellationToken, IterationP0Schema.LockSql);
        await runner.RunOnceAsync(VolumeSchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(VolumeSchema.UpSql, ct),
            cancellationToken, VolumeSchema.LockSql);
        await runner.RunOnceAsync(TaskRecoverySchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(TaskRecoverySchema.UpSql, ct),
            cancellationToken, TaskRecoverySchema.LockSql);
        await runner.RunOnceAsync(IterationRound2Schema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(IterationRound2Schema.UpSql, ct),
            cancellationToken, IterationRound2Schema.LockSql);
        await runner.RunOnceAsync(ChapterIdentityPolicySchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(ChapterIdentityPolicySchema.UpSql, ct),
            cancellationToken, ChapterIdentityPolicySchema.LockSql);
        await runner.RunOnceAsync(DraftOutputSchema.Version,
            (context, ct) => context.Database.ExecuteSqlRawAsync(DraftOutputSchema.UpSql, ct),
            cancellationToken, DraftOutputSchema.LockSql);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
