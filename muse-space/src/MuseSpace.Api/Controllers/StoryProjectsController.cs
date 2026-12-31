using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Services;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Services.Story;
using MuseSpace.Contracts.Common;
using MuseSpace.Contracts.Story;

namespace MuseSpace.Api.Controllers;

[ApiController]
[Route("api/projects")]
public class StoryProjectsController : ControllerBase
{
    private readonly StoryProjectAppService _service;
    private readonly IGenerationRecordRepository _generationRepo;
    private readonly ProjectDeletionService _deletion;

    public StoryProjectsController(
        StoryProjectAppService service,
        IGenerationRecordRepository generationRepo,
        ProjectDeletionService deletion)
    {
        _service = service;
        _generationRepo = generationRepo;
        _deletion = deletion;
    }

    /// <summary>解析当前请求的 userId：有 JWT 则取其 NameIdentifier，无 JWT 则返回 null（游客）</summary>
    private Guid? CurrentUserId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpPost]
    public async Task<ActionResult<ApiResponse<StoryProjectResponse>>> Create(
        [FromBody] CreateStoryProjectRequest request, CancellationToken cancellationToken)
    {
        var result = await _service.CreateAsync(request, CurrentUserId, cancellationToken);
        return Ok(ApiResponse<StoryProjectResponse>.Ok(result));
    }

    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<StoryProjectResponse>>>> GetAll(CancellationToken cancellationToken)
    {
        // 游客 null → 游客共享项目；登录用户 → 自己的私有项目
        var result = await _service.GetByUserIdAsync(CurrentUserId, cancellationToken);
        foreach(var item in result) item.FirstCaseNativeDraft = HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(NativeFirstCaseScope.FeatureSetting) && await NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,item.Id,cancellationToken);
        return Ok(ApiResponse<List<StoryProjectResponse>>.Ok(result));
    }

    [HttpGet("{id:guid}")]
    [ProjectAccess("id")]
    public async Task<ActionResult<ApiResponse<StoryProjectResponse>>> GetById(
        Guid id, CancellationToken cancellationToken)
    {
        var result = await _service.GetByIdAsync(id, cancellationToken);
        if (result is null) return NotFound(ApiResponse<StoryProjectResponse>.Fail("Project not found"));
        result.FirstCaseNativeDraft = HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(NativeFirstCaseScope.FeatureSetting) && await NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,id,cancellationToken);
        return Ok(ApiResponse<StoryProjectResponse>.Ok(result));
    }

    [HttpPatch("{id:guid}")]
    [ProjectAccess("id")]
    public async Task<ActionResult<ApiResponse<StoryProjectResponse>>> Update(
        Guid id, [FromBody] UpdateStoryProjectRequest request, CancellationToken cancellationToken)
    {
        var result = await _service.UpdateAsync(id, request, cancellationToken);
        if (result is null) return NotFound(ApiResponse<StoryProjectResponse>.Fail("Project not found"));
        return Ok(ApiResponse<StoryProjectResponse>.Ok(result));
    }

    [HttpDelete("{id:guid}")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(Guid id, CancellationToken cancellationToken)
    {
        var requesterId = CurrentUserId;
        if (User.Identity?.IsAuthenticated == true && requesterId is null)
            return Unauthorized(ApiResponse<bool>.Fail("Invalid user identity"));

        var result = await _deletion.DeleteAsync(id, requesterId, isAdmin: false, cancellationToken);
        return result switch
        {
            ProjectDeletionResult.Deleted => Ok(ApiResponse<bool>.Ok(true)),
            ProjectDeletionResult.Forbidden => StatusCode(StatusCodes.Status403Forbidden,
                ApiResponse<bool>.Fail("无权删除该项目")),
            _ => NotFound(ApiResponse<bool>.Fail("Project not found"))
        };
    }

    [HttpGet("{id:guid}/generation-stats")]
    [ProjectAccess("id")]
    public async Task<ActionResult<ApiResponse<ProjectGenerationStats>>> GetGenerationStats(
        Guid id, CancellationToken cancellationToken)
    {
        var stats = await _generationRepo.GetProjectStatsAsync(id, cancellationToken);
        return Ok(ApiResponse<ProjectGenerationStats>.Ok(stats));
    }
}
