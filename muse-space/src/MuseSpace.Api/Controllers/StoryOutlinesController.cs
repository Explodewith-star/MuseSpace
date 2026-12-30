using Hangfire;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Application.Services.Story;
using MuseSpace.Contracts.Common;
using MuseSpace.Contracts.Outlines;
using MuseSpace.Infrastructure.Jobs;
using System.Security.Claims;

namespace MuseSpace.Api.Controllers;

[ApiController]
[Route("api/projects/{projectId:guid}/outlines")]
[ProjectAccess]
public sealed class StoryOutlinesController : ControllerBase
{
    private readonly StoryOutlineAppService _service;
    private readonly IBackgroundJobClient _backgroundJobs;

    public StoryOutlinesController(StoryOutlineAppService service, IBackgroundJobClient backgroundJobs)
    {
        _service = service;
        _backgroundJobs = backgroundJobs;
    }

    private Guid? CurrentUserId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private Task<bool> ProtectedRoleProject(Guid project,CancellationToken ct) =>
        HttpContext.RequestServices.GetRequiredService<MuseSpaceDbContext>().Chapters.AnyAsync(c=>c.StoryProjectId==project&&
            c.IdentityPolicyJson!=null&&c.IdentityPolicyJson.StartsWith("{\"version\":2,"),ct);

    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<StoryOutlineResponse>>>> GetAll(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var result = await _service.GetByProjectAsync(projectId, cancellationToken);
        return Ok(ApiResponse<List<StoryOutlineResponse>>.Ok(result));
    }

    [HttpGet("{outlineId:guid}")]
    public async Task<ActionResult<ApiResponse<StoryOutlineResponse>>> GetById(
        Guid projectId,
        Guid outlineId,
        CancellationToken cancellationToken)
    {
        var result = await _service.GetByIdAsync(projectId, outlineId, cancellationToken);
        if (result is null) return NotFound(ApiResponse<StoryOutlineResponse>.Fail("Outline not found"));
        return Ok(ApiResponse<StoryOutlineResponse>.Ok(result));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResponse<StoryOutlineResponse>>> Create(
        Guid projectId,
        [FromBody] CreateStoryOutlineRequest request,
        CancellationToken cancellationToken)
    {
        if (await ProtectedRoleProject(projectId,cancellationToken)||await MuseSpace.Api.Services.NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,projectId,cancellationToken)) return Conflict(ApiResponse<StoryOutlineResponse>.Fail("首案仅允许本机专用单章入口。"));
        var result = await _service.CreateAsync(projectId, request, cancellationToken);
        return Ok(ApiResponse<StoryOutlineResponse>.Ok(result));
    }

    [HttpPatch("{outlineId:guid}")]
    public async Task<ActionResult<ApiResponse<StoryOutlineResponse>>> Update(
        Guid projectId,
        Guid outlineId,
        [FromBody] UpdateStoryOutlineRequest request,
        CancellationToken cancellationToken)
    {
        if(await ProtectedRoleProject(projectId,cancellationToken))return Conflict(ApiResponse<StoryOutlineResponse>.Fail("角色线禁止更换大纲来源。"));
        var result = await _service.UpdateAsync(projectId, outlineId, request, cancellationToken);
        if (result is null) return NotFound(ApiResponse<StoryOutlineResponse>.Fail("Outline not found"));
        return Ok(ApiResponse<StoryOutlineResponse>.Ok(result));
    }

    [HttpDelete("{outlineId:guid}")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(
        Guid projectId,
        Guid outlineId,
        CancellationToken cancellationToken)
    {
        if(await ProtectedRoleProject(projectId,cancellationToken))return Conflict(ApiResponse<bool>.Fail("角色线禁止更换大纲来源。"));
        var deleted = await _service.DeleteAsync(projectId, outlineId, cancellationToken);
        if (!deleted) return BadRequest(ApiResponse<bool>.Fail("默认大纲不可删除，或大纲不存在"));
        return Ok(ApiResponse<bool>.Ok(true));
    }

    /// <summary>提交大纲调整任务（展开/合并指定章节）。</summary>
    [HttpPost("{outlineId:guid}/adjust")]
    public async Task<ActionResult<ApiResponse<string>>> Adjust(
        Guid projectId,
        Guid outlineId,
        [FromBody] AdjustOutlineRequest request,CancellationToken cancellationToken)
    {
        if(await ProtectedRoleProject(projectId,cancellationToken)||await MuseSpace.Api.Services.NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,projectId,cancellationToken)) return Conflict(ApiResponse<string>.Fail("首案禁止自动大纲调整。"));
        if (string.IsNullOrWhiteSpace(request.Instruction))
            return BadRequest(ApiResponse<string>.Fail("调整指令不能为空"));
        if (request.TargetChapterNumbers.Count == 0)
            return BadRequest(ApiResponse<string>.Fail("请指定目标章节编号"));

        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<OutlineAdjustJob>(
            job => job.ExecuteAsync(
                projectId, outlineId,
                request.Instruction,
                request.TargetChapterNumbers,
                request.TargetCount,
                userId));
        return Ok(ApiResponse<string>.Ok("大纲调整任务已提交"));
    }

    /// <summary>批量为大纲下所有缺失计划字段的章节补充 Conflict / EmotionCurve / MustIncludePoints。</summary>
    [HttpPost("{outlineId:guid}/enrich-chapter-plans")]
    public async Task<ActionResult<ApiResponse<string>>> EnrichChapterPlans(Guid projectId, Guid outlineId,CancellationToken ct)
    {
        if(await ProtectedRoleProject(projectId,ct)||await MuseSpace.Api.Services.NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,projectId,ct)) return Conflict(ApiResponse<string>.Fail("首案禁止自动大纲扩展。"));
        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<ChapterPlanEnrichJob>(
            job => job.ExecuteByOutlineAsync(projectId, outlineId, userId));
        return Ok(ApiResponse<string>.Ok("已提交批量章节计划补充任务"));
    }
}
