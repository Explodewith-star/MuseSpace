using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.Api.Controllers;

[ApiController]
[Authorize]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/first-case-original-draft-v1")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class FirstCaseOriginalDraftController(IOriginalDraftTrialRuntime trial, MuseSpaceDbContext db, IConfiguration cfg) : ControllerBase
{
    [HttpGet]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<OriginalDraftTrialStatus>>> Get(
        Guid projectId, Guid chapterId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ProjectRequesterIdentity.TryRead(User, out var requester) || requester is not Guid owner)
            return Unauthorized(ApiResponse<OriginalDraftTrialStatus>.Fail("请使用本项目的个人账号登录。"));
        if (await NativeFirstCaseScope.ReadAsync(db, cfg, owner, projectId, chapterId, ct) is not null)
            return NotFound(ApiResponse<OriginalDraftTrialStatus>.Fail("请使用首案本机专用入口。"));
        Guid? taskId = null;
        if (Request.Query.Count > 0)
        {
            if (Request.Query.Count != 1 || !Request.Query.Keys.Contains("taskId", StringComparer.Ordinal) ||
                !Request.Query.TryGetValue("taskId", out var values) || values.Count != 1 ||
                !Guid.TryParseExact(values[0], "D", out var id) || id == Guid.Empty)
                return InvalidBinding();
            taskId = id;
        }
        try { return Reply(await trial.ReadAsync(owner, projectId, chapterId, taskId, ct)); }
        catch (Exception) when (!ct.IsCancellationRequested) { return Reply(null); }
    }

    [HttpPost]
    [SkipLlmPreference]
    [RequestSizeLimit(1024)]
    public async Task<ActionResult<ApiResponse<OriginalDraftTrialStatus>>> Submit(
        Guid projectId, Guid chapterId, [FromBody] JsonElement body, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ProjectRequesterIdentity.TryRead(User, out var requester) || requester is not Guid owner)
            return Unauthorized(ApiResponse<OriginalDraftTrialStatus>.Fail("请使用本项目的个人账号登录。"));
        if (await NativeFirstCaseScope.ReadAsync(db, cfg, owner, projectId, chapterId, ct) is not null)
            return NotFound(ApiResponse<OriginalDraftTrialStatus>.Fail("请使用首案本机专用入口。"));
        if (Request.Query.Count != 0 || !TryReadSubmission(body, out var submission)) return InvalidBinding();
        try { return Reply(await trial.SubmitAsync(owner, projectId, chapterId, submission!, ct)); }
        catch (Exception) when (!ct.IsCancellationRequested) { return Reply(null); }
    }

    private ActionResult<ApiResponse<OriginalDraftTrialStatus>> Reply(OriginalDraftTrialStatus? state) => state is null
        ? StatusCode(StatusCodes.Status503ServiceUnavailable,
            ApiResponse<OriginalDraftTrialStatus>.Fail("原首稿任务、批准资料或受限写手未确认，不能生成。"))
        : Ok(ApiResponse<OriginalDraftTrialStatus>.Ok(state));

    private UnprocessableEntityObjectResult InvalidBinding() =>
        UnprocessableEntity(ApiResponse<OriginalDraftTrialStatus>.Fail("只核查原首稿任务，不接受额外参数。"));

    private static bool TryReadSubmission(JsonElement body, out OriginalDraftTrialSubmission? result)
    {
        result = null;
        if (body.ValueKind != JsonValueKind.Object) return false;
        var task = Guid.Empty;
        var request = Guid.Empty;
        uint version = 0;
        foreach (var p in body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "taskId" when task == Guid.Empty && TryId(p.Value, out task): break;
                case "requestId" when request == Guid.Empty && TryId(p.Value, out request): break;
                case "chapterVersion" when version == 0 && p.Value.ValueKind == JsonValueKind.Number &&
                   p.Value.GetRawText().All(char.IsAsciiDigit) && p.Value.TryGetUInt32(out version) && version > 0: break;
                default: return false;
            }
        }
        if (task == Guid.Empty || request == Guid.Empty || version == 0) return false;
        result = new(task, request, version);
        return true;

        static bool TryId(JsonElement value, out Guid id)
        {
            id = Guid.Empty;
            return value.ValueKind == JsonValueKind.String &&
                Guid.TryParseExact(value.GetString(), "D", out id) && id != Guid.Empty;
        }
    }
}
