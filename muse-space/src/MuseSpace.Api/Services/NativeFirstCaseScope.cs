using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Controllers;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Services;

internal static class NativeFirstCaseScope
{
    public const string FeatureSetting = "FirstCaseNativeDraft:Enabled";
    internal sealed record Target(Guid BranchId, Guid OutlineId, Chapter Chapter);
    internal static async Task<Target?> ReadAsync(MuseSpaceDbContext db, IConfiguration cfg,
        Guid? owner, Guid project, Guid chapter, CancellationToken ct)
    {
        if(!cfg.GetValue<bool>(FeatureSetting) || !await IsProjectAsync(db,cfg,owner,project,ct)) return null;
        var (branch, outline) = FirstCaseProjectPreparationController.PreparedOriginalIds(project);
        var c = await db.Chapters.AsNoTracking().SingleOrDefaultAsync(c => c.Id == chapter &&
            c.StoryProjectId == project && c.StoryOutlineId == outline && c.Number >= 1 && c.Number <= 8, ct);
        return c is null ? null : new(branch, outline, c);
    }
    internal static async Task<bool> IsProjectAsync(MuseSpaceDbContext db,IConfiguration cfg,
        Guid? owner,Guid project,CancellationToken ct)
    {
        if (owner is not Guid id || id == Guid.Empty) return false;
        var (branch, outline) = FirstCaseProjectPreparationController.PreparedOriginalIds(project);
        if (!await db.StoryProjects.AsNoTracking().AnyAsync(p => p.Id == project && p.UserId == id && p.OutlineType == "原创主线", ct)
            || !await db.OutlineChains.AsNoTracking().AnyAsync(b => b.Id == branch && b.StoryProjectId == project && b.Mode == GenerationMode.Original, ct)
            || !await db.StoryOutlines.AsNoTracking().AnyAsync(o => o.Id == outline && o.StoryProjectId == project &&
                o.ChainId == branch && o.ChainIndex == 1 && o.Mode == GenerationMode.Original && o.IsDefault &&
                o.PreviousOutlineId == null && o.SourceNovelId == null, ct)) return false;
        return true;
    }
    internal static Task<bool> IsProjectAsync(HttpContext context, Guid? owner, Guid project, CancellationToken ct)
        => IsProjectAsync(context.RequestServices.GetRequiredService<MuseSpaceDbContext>(),
            context.RequestServices.GetRequiredService<IConfiguration>(),owner,project,ct);
}
