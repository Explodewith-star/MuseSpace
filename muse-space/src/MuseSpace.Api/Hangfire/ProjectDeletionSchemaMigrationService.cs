using Microsoft.EntityFrameworkCore;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Hangfire;

public sealed class ProjectDeletionSchemaMigrationService(
    IServiceScopeFactory scopeFactory,
    ILogger<ProjectDeletionSchemaMigrationService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MuseSpaceDbContext>();
        var runner = new SchemaMigrationRunner(db, logger);
        await runner.RunOnceAsync(ProjectDeletionSchema.Version, async (context, ct) =>
        {
            await context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(hashtext('musespace.project_deletion_v1'))", ct);
            await context.Database.ExecuteSqlRawAsync(ProjectDeletionSchema.UpSql, ct);
        }, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
