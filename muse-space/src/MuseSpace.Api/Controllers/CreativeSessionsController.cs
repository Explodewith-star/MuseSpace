using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Application.Abstractions.Features;
using MuseSpace.Contracts.Common;
using MuseSpace.Contracts.CreativeSessions;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Api.Controllers;

/// <summary>
/// 创作引导会话 API。
/// 提供多轮对话式大纲规划引导，最终将确认的创作方向提交为标准大纲规划 Job。
/// </summary>
[ApiController]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/creative-sessions")]
public sealed class CreativeSessionsController : ControllerBase
{
    private readonly ICreativeSessionService _service;
    private readonly ILogger<CreativeSessionsController> _logger;

    public CreativeSessionsController(
        ICreativeSessionService service,
        ILogger<CreativeSessionsController> logger)
    {
        _service = service;
        _logger = logger;
    }

    private Guid? CurrentUserId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    // ──────────────────────────────────────────────────────────────────────────
    // POST /creative-sessions  —  开始新会话
    // ──────────────────────────────────────────────────────────────────────────

    [HttpPost]
    public async Task<ActionResult<ApiResponse<CreativeSessionResponse>>> Start(
        Guid projectId,
        [FromBody] StartCreativeSessionRequest request,
        CancellationToken ct)
    {
        var session = await _service.StartSessionAsync(projectId, request.StoryOutlineId, CurrentUserId, ct);
        return Ok(ApiResponse<CreativeSessionResponse>.Ok(MapSession(session)));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // GET /creative-sessions/{sessionId}  —  获取会话 + 消息历史
    // ──────────────────────────────────────────────────────────────────────────

    [HttpGet("{sessionId:guid}")]
    public async Task<ActionResult<ApiResponse<CreativeSessionResponse>>> Get(
        Guid projectId,
        Guid sessionId,
        CancellationToken ct)
    {
        var session = await _service.GetSessionAsync(sessionId, projectId, ct);
        if (session is null)
            return NotFound(ApiResponse<CreativeSessionResponse>.Fail("会话不存在"));
        return Ok(ApiResponse<CreativeSessionResponse>.Ok(MapSession(session)));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // POST /creative-sessions/{sessionId}/messages  —  发送消息（SSE 流式）
    // ──────────────────────────────────────────────────────────────────────────

    [HttpPost("{sessionId:guid}/messages")]
    public async Task SendMessage(
        Guid projectId,
        Guid sessionId,
        [FromBody] SendCreativeMessageRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            Response.StatusCode = 400;
            return;
        }

        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no"; // 关闭 Nginx 缓冲，确保实时推送

        Guid messageId = Guid.Empty;
        bool isReady = false;

        try
        {
            await foreach (var token in _service.SendMessageStreamAsync(
                sessionId,
                request.Content,
                onDone: (id, ready) => { messageId = id; isReady = ready; },
                ct: ct))
            {
                var tokenEvent = JsonSerializer.Serialize(new { type = "token", content = token });
                await Response.WriteAsync($"data: {tokenEvent}\n\n", Encoding.UTF8, ct);
                await Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开连接，正常退出
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreativeSession {SessionId} SendMessage failed", sessionId);
            var errEvent = JsonSerializer.Serialize(new { type = "error", message = "生成失败，请重试" });
            await Response.WriteAsync($"data: {errEvent}\n\n", Encoding.UTF8, ct);
            await Response.Body.FlushAsync(ct);
            return;
        }

        // 流结束，发送 done 事件（含消息 ID 和 ready 标记）
        var doneEvent = JsonSerializer.Serialize(new { type = "done", messageId, ready = isReady });
        await Response.WriteAsync($"data: {doneEvent}\n\n", Encoding.UTF8, ct);
        await Response.Body.FlushAsync(ct);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // POST /creative-sessions/{sessionId}/confirm  —  确认并生成大纲
    // ──────────────────────────────────────────────────────────────────────────

    [HttpPost("{sessionId:guid}/confirm")]
    public async Task<ActionResult<ApiResponse<ConfirmCreativeSessionResponse>>> Confirm(
        Guid projectId,
        Guid sessionId,
        CancellationToken ct)
    {
        try
        {
            await _service.ConfirmAndGenerateOutlineAsync(sessionId, projectId, CurrentUserId, ct);
            return Ok(ApiResponse<ConfirmCreativeSessionResponse>.Ok(new ConfirmCreativeSessionResponse
            {
                JobEnqueued = true,
                Message = "大纲规划任务已提交，请稍候…",
            }));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ApiResponse<ConfirmCreativeSessionResponse>.Fail(ex.Message));
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // DELETE /creative-sessions/{sessionId}  —  取消会话
    // ──────────────────────────────────────────────────────────────────────────

    [HttpDelete("{sessionId:guid}")]
    public async Task<ActionResult<ApiResponse<object>>> Cancel(
        Guid projectId,
        Guid sessionId,
        CancellationToken ct)
    {
        await _service.CancelSessionAsync(sessionId, projectId, ct);
        return Ok(ApiResponse<object>.Ok(null));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 映射辅助
    // ──────────────────────────────────────────────────────────────────────────

    private static CreativeSessionResponse MapSession(Domain.Entities.CreativeSession s) => new()
    {
        Id = s.Id,
        StoryProjectId = s.StoryProjectId,
        StoryOutlineId = s.StoryOutlineId,
        Status = s.Status.ToString(),
        Type = s.Type.ToString(),
        ResultSuggestionId = s.ResultSuggestionId,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        Messages = s.Messages
            .OrderBy(m => m.CreatedAt)
            .Select(m => new CreativeMessageResponse
            {
                Id = m.Id,
                Role = m.Role,
                Content = m.Content,
                Purpose = m.Purpose.ToString(),
                CreatedAt = m.CreatedAt,
            }).ToList(),
    };
}
