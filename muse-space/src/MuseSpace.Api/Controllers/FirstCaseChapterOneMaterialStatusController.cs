using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Services;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>Reports a technical material match for a prepared private first-chapter scope only.</summary>
[ApiController]
[Authorize]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/first-case-material-status-v1")]
public sealed class FirstCaseChapterOneMaterialStatusController(MuseSpaceDbContext db, IConfiguration configuration)
    : ControllerBase
{
    public const string FeatureSetting = "FirstCaseChapterOneMaterialStatus:Enabled";
    public const string Awaiting = "AwaitingMaterials";
    public const string Verify = "NeedsVerification";
    public const string Matched = "MaterialsMatch";
    public const string UnsupportedTaskEvidence = "NoVerifiedSameRunTask";

    public sealed record MaterialStatus(int ContractVersion, string Materials, uint ChapterVersion, string TaskEvidence);

    [HttpGet]
    [global::MuseSpace.Api.Middleware.SkipLlmPreference]
    public Task<ActionResult<ApiResponse<MaterialStatus>>> Get(Guid projectId, Guid chapterId, CancellationToken ct)
        => ReadAsync(projectId, chapterId, originalOnly: false, ct);

    private async Task<ActionResult<ApiResponse<MaterialStatus>>> ReadAsync(
        Guid projectId, Guid chapterId, bool originalOnly, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!bool.TryParse(configuration[FeatureSetting], out var enabled) || !enabled)
            return NotFound(ApiResponse<MaterialStatus>.Fail("首章资料状态未开放。"));
        if (!ProjectRequesterIdentity.TryRead(User, out var requester) || requester is not Guid ownerId)
            return Unauthorized(ApiResponse<MaterialStatus>.Fail("请使用项目负责人的个人账号登录。"));
        if (Request.Query.Count != 0)
            return UnprocessableEntity(ApiResponse<MaterialStatus>.Fail("仅按当前项目与本章读取，不接受额外参数。"));

        var target = await PreparedOriginalFirstChapterRead.FindAsync(db, ownerId, projectId, chapterId, ct);
        if (target is null)
            return NotFound(ApiResponse<MaterialStatus>.Fail("未找到当前首案的第 1 章。"));
        if (target.ChapterVersion == 0)
            return Result(Verify, target.ChapterVersion);

        // Reuse the independent operator pin, schema, per-source SHA and content checks.
        // Methods below compare only the exact target of the already verified manifest.
        // The pilot may only report a match for the writer's actual original-only pin.
        // In particular, a valid full-chapter pin cannot stand in for an absent pilot pin.
        var approval = originalOnly
            ? ApprovedBlankFirstChapter.ReadConfiguredForOriginalDraft(out var materialConfigured)
            : ApprovedBlankFirstChapter.ReadConfigured(out materialConfigured);
        if (approval is null)
            return Result(materialConfigured ? Verify : Awaiting, target.ChapterVersion);
        if (!approval.TargetsMaterialStatus(target.OwnerId, target.ProjectId, target.BranchId, target.OutlineId, target.ChapterId))
            return Result(Awaiting, target.ChapterVersion); // Do not reveal approval metadata for another scope.
        if (!approval.MaterialVersionsMatch(target.ChainIndex, target.OutlineVersion, target.ChapterVersion))
            return Result(Verify, target.ChapterVersion);

        // Reuse the writer's target guard, including the blank planned chapter requirement.
        // Do not read task, grant, writer, queue or provider state; a material match is not readiness.
        if (originalOnly && !await approval.TargetMatchesAsync(db, ct))
            return Result(Verify, target.ChapterVersion);

        return Result(Matched, target.ChapterVersion);
    }

    public sealed record MaterialStatusV2(int ContractVersion, Guid ProjectId, Guid ChapterId, string Materials,
        uint ChapterVersion, string TaskEvidence);

    // Separate route/contract preserves V1. Only a successful authorized V1 scope read can supply V2 identity.
    [HttpGet("/api/projects/{projectId:guid}/chapters/{chapterId:guid}/first-case-material-status-v2")]
    [global::MuseSpace.Api.Middleware.SkipLlmPreference]
    public Task<ActionResult<ApiResponse<MaterialStatusV2>>> GetV2(Guid projectId, Guid chapterId, CancellationToken ct)
        => ReadBoundAsync(projectId, chapterId, originalOnly: false, ct);

    [HttpGet("/api/projects/{projectId:guid}/chapters/{chapterId:guid}/first-case-original-draft-material-status-v3")]
    [global::MuseSpace.Api.Middleware.SkipLlmPreference]
    public Task<ActionResult<ApiResponse<MaterialStatusV2>>> GetOriginalDraftMaterialStatus(
        Guid projectId, Guid chapterId, CancellationToken ct)
        => ReadBoundAsync(projectId, chapterId, originalOnly: true, ct);

    private async Task<ActionResult<ApiResponse<MaterialStatusV2>>> ReadBoundAsync(
        Guid projectId, Guid chapterId, bool originalOnly, CancellationToken ct)
    {
        var status = await ReadAsync(projectId, chapterId, originalOnly, ct);
        if (status.Result is OkObjectResult { Value: ApiResponse<MaterialStatus> { Success: true, Data: { } read } })
            return Ok(ApiResponse<MaterialStatusV2>.Ok(new(originalOnly ? 3 : 2, projectId, chapterId,
                read.Materials, read.ChapterVersion, read.TaskEvidence)));
        if (status.Result is ObjectResult { StatusCode: int code, Value: ApiResponse<MaterialStatus> { Success: false } error })
            return StatusCode(code, ApiResponse<MaterialStatusV2>.Fail(error.ErrorMessage ?? "无法核实首章资料。"));
        // An unexpected V1 outcome cannot produce a trusted scope echo.
        return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse<MaterialStatusV2>.Fail("无法核实首章资料。"));
    }

    private OkObjectResult Result(string materials, uint version) =>
        Ok(ApiResponse<MaterialStatus>.Ok(new(1, materials, version, UnsupportedTaskEvidence)));
}
