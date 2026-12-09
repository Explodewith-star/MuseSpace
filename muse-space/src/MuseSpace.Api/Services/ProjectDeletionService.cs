using Microsoft.EntityFrameworkCore;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Services;

public sealed class ProjectDeletionService(MuseSpaceDbContext db)
{
    public async Task<ProjectDeletionResult> DeleteAsync(
        Guid projectId, Guid? requesterId, bool isAdmin, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var owners = await db.Database.SqlQuery<Guid?>($"""
            SELECT "UserId" FROM public.story_projects WHERE "Id" = {projectId} FOR UPDATE
            """).ToListAsync(ct);

        if (owners.Count == 0)
            return ProjectDeletionResult.NotFound;
        if (!isAdmin && owners[0] != requesterId)
            return ProjectDeletionResult.Forbidden;

        await db.StoryProjects.Where(project => project.Id == projectId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return ProjectDeletionResult.Deleted;
    }
}

public enum ProjectDeletionResult
{
    Deleted,
    NotFound,
    Forbidden
}
