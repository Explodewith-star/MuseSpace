using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Authorization;

/// <summary>
/// 校验路由参数 <c>projectId</c> 指向的项目归属于当前用户（或当前用户为游客时项目也是游客项目）。
/// 用法：在 Controller / Action 上标注 <c>[ProjectAccess]</c>。
/// 默认按路由 <c>projectId</c> 校验；既有路由可显式指定参数名称，例如 <c>id</c>。
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class ProjectAccessAttribute(string routeParameter = "projectId") : Attribute, IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (!context.RouteData.Values.TryGetValue(routeParameter, out var raw) ||
            raw is null || !Guid.TryParse(raw.ToString(), out var projectId))
        {
            context.Result = new BadRequestObjectResult(
                ApiResponse<object>.Fail("缺少有效的项目路由参数"));
            return;
        }

        var db = context.HttpContext.RequestServices.GetRequiredService<MuseSpaceDbContext>();
        var project = await db.StoryProjects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.UserId })
            .SingleOrDefaultAsync(context.HttpContext.RequestAborted);
        if (project is null)
        {
            context.Result = new NotFoundObjectResult(ApiResponse<object>.Fail("项目不存在"));
            return;
        }

        if (!ProjectRequesterIdentity.TryRead(context.HttpContext.User, out var currentUserId))
        {
            context.Result = new UnauthorizedObjectResult(ApiResponse<object>.Fail("无法识别当前用户"));
            return;
        }

        // The existing public rule is visitor-to-visitor (null owner). No implicit collaborator or admin bypass.
        if (project.UserId != currentUserId)
        {
            context.Result = new ObjectResult(ApiResponse<object>.Fail("无权访问该项目"))
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };
        }
    }
}
