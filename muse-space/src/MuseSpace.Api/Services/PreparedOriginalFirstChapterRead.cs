using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Controllers;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Services;

/// <summary>Single owner-scoped snapshot of prepared first-chapter identity, not a writer or approval source.</summary>
internal static class PreparedOriginalFirstChapterRead
{
    internal sealed record Target(Guid OwnerId, Guid ProjectId, Guid BranchId, Guid OutlineId,
        Guid ChapterId, uint ChapterVersion, DateTime OutlineVersion, int ChainIndex);

    internal static Task<Target?> FindAsync(
        MuseSpaceDbContext db, Guid ownerId, Guid projectId, Guid chapterId, CancellationToken ct)
    {
        var (branchId, outlineId) = FirstCaseProjectPreparationController.PreparedOriginalIds(projectId);
        // Project owner, shape and version are queried together; never hydrate Chapter/Outline content or task/history.
        return (from c in db.Chapters.AsNoTracking()
                join p in db.StoryProjects.AsNoTracking() on c.StoryProjectId equals p.Id
                join o in db.StoryOutlines.AsNoTracking() on c.StoryOutlineId equals o.Id
                join b in db.OutlineChains.AsNoTracking() on o.ChainId equals (Guid?)b.Id
                where p.Id == projectId && p.UserId == ownerId && p.OutlineType == "原创主线"
                    && c.Id == chapterId && c.Number == 1
                    && o.Id == outlineId && o.StoryProjectId == p.Id && o.ChainIndex == 1
                    && o.Mode == GenerationMode.Original && o.IsDefault && o.PreviousOutlineId == null
                    && o.SourceNovelId == null && o.SourceRangeStart == null && o.SourceRangeEnd == null
                    && (o.BranchTopic == null || o.BranchTopic == "")
                    && (o.ContinuationAnchor == null || o.ContinuationAnchor == "")
                    && b.Id == branchId && b.StoryProjectId == p.Id && b.Mode == GenerationMode.Original
                select new Target(ownerId, p.Id, b.Id, o.Id, c.Id, c.Version, o.UpdatedAt, o.ChainIndex))
            .SingleOrDefaultAsync(ct);
    }
}
