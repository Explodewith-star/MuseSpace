using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>Versioned view metadata and scope from one owner-verified prepared Original snapshot.</summary>
[ApiController]
[Authorize]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/prepared-first-case-page-v1")]
public sealed class FirstCaseChapterOnePreparedPageController(MuseSpaceDbContext db, IConfiguration configuration)
    : ControllerBase
{
    public const string FeatureSetting = "FirstCaseChapterOnePreparedPage:Enabled";
    public const string ScopeEvidence = "OwnerPreparedOriginalCh1V1";
    public sealed record ChapterHeader(Guid ProjectId, Guid OutlineId, Guid ChapterId, int ChapterNumber, uint ChapterVersion);
    public sealed record PreparedScope(string Evidence, Guid OwnerId, Guid ProjectId, Guid BranchId, Guid OutlineId,
        Guid ChapterId, uint ChapterVersion);
    public sealed record Frame(int ContractVersion, ChapterHeader Page, PreparedScope Prepared);

    [HttpGet]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<Frame>>> Get(Guid projectId, Guid chapterId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!bool.TryParse(configuration[FeatureSetting], out var enabled) || !enabled)
            return NotFound(ApiResponse<Frame>.Fail("首案章页范围未开放。"));
        if (!ProjectRequesterIdentity.TryRead(User, out var requester) || requester is not Guid ownerId)
            return Unauthorized(ApiResponse<Frame>.Fail("请使用项目负责人的个人账号登录。"));
        if (Request.Query.Count != 0)
            return UnprocessableEntity(ApiResponse<Frame>.Fail("仅按当前项目与本章读取，不接受额外参数。"));

        var row = await PreparedOriginalFirstChapterRead.FindAsync(db, ownerId, projectId, chapterId, ct);
        if (row is null || row.ChapterVersion == 0)
            return NotFound(ApiResponse<Frame>.Fail("未找到可核对版本的首案第 1 章。"));

        // Marker carries no material approval or task authority, and must not be grafted onto an ordinary stale view.
        return Ok(ApiResponse<Frame>.Ok(new(1,
            new(row.ProjectId, row.OutlineId, row.ChapterId, 1, row.ChapterVersion),
            new(ScopeEvidence, row.OwnerId, row.ProjectId, row.BranchId, row.OutlineId, row.ChapterId, row.ChapterVersion))));
    }
}
