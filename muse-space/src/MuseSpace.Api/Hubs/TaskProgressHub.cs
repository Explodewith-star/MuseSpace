using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace MuseSpace.Api.Hubs;

/// <summary>统一后台任务进度 Hub，前端按 userId 加入分组。</summary>
[Authorize]
public sealed class TaskProgressHub : Hub
{
    public Task JoinUserGroup(string userId) => Groups.AddToGroupAsync(Context.ConnectionId, OwnGroup(userId));

    public Task LeaveUserGroup(string userId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, OwnGroup(userId));

    private string OwnGroup(string userId)
    {
        if (!Guid.TryParse(userId, out var requested) || !Guid.TryParse(Context.UserIdentifier, out var actual)
            || requested != actual)
            throw new HubException("无权访问该任务分组");
        return $"user-{actual}";
    }
}
