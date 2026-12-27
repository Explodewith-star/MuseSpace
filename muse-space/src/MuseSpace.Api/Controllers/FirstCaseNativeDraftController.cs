using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Contracts.Common;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>Explicit original first-case native lane, no client manuscript, no fallback or resend.</summary>
[ApiController]
[Authorize(Roles = "User")]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/first-case-native-draft-v1")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class FirstCaseNativeDraftController(MuseSpaceDbContext db, IConfiguration cfg,
    ChapterDraftTracker tasks, IBackgroundJobClient jobs, IPromptTemplateProvider templates, IPromptTemplateRenderer renderer, ITokenCounter tokens) : ControllerBase
{
    public sealed record Status(int ContractVersion, string State, Guid OwnerId, Guid ProjectId,
        Guid BranchId, Guid OutlineId, Guid ChapterId, int ChapterNumber, uint CurrentChapterVersion,
        Guid? RunId, Guid? RequestId, Guid? TaskId, uint? ApprovedChapterVersion, string? ApprovalSha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceiptState = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CostState = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SyntheticRetryAvailable = null);
    private Status Describe(Guid owner, Guid project, NativeFirstCaseScope.Target t, string state,
        NativeFirstCaseApproval.Admission? pin = null) => new(1, state, owner, project, t.BranchId, t.OutlineId,
            t.Chapter.Id, t.Chapter.Number, t.Chapter.Version, pin?.RunId, pin?.RequestId, pin?.TaskId,
            pin?.ChapterVersion, pin?.ApprovalSha256, SyntheticRetryAvailable:
            NativeFirstCaseApproval.SyntheticRetryConfigured ? true : null);
    private async Task<NativeFirstCaseScope.Target?> Target(Guid owner, Guid project, Guid chapter, CancellationToken ct)
        => await NativeFirstCaseScope.ReadAsync(db, cfg, owner, project, chapter, ct);
    private static bool MatchesTarget(NativeFirstCaseApproval.Admission pin, Guid owner, Guid project,
        NativeFirstCaseScope.Target t) => pin.OwnerId == owner && pin.ProjectId == project &&
            pin.BranchId == t.BranchId && pin.OutlineId == t.OutlineId && pin.ChapterId == t.Chapter.Id &&
            pin.TaskId == t.Chapter.Id && pin.ChapterNumber == t.Chapter.Number;

    private static bool MatchesOriginal(NativeFirstCaseApproval.Admission pin, BackgroundTaskRecord task) =>
        task.Id == pin.TaskId && task.RequestId == pin.RequestId && task.UserId == pin.OwnerId &&
        task.StoryProjectId == pin.ProjectId && task.ChapterId == pin.ChapterId && task.ChapterVersion == pin.ChapterVersion;

    private Task<BackgroundTaskRecord?> FindNativeRequest(Guid owner, Guid project, Guid chapter, Guid request,
        CancellationToken ct) => db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t =>
            t.UserId == owner && t.StoryProjectId == project && t.ChapterId == chapter &&
            t.RequestId == request && t.TaskType == BackgroundTaskType.ChapterDraftGeneration &&
            t.Provider == LocalDotPhases.Provider, ct);

    [HttpGet]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<Status>>> Get(Guid projectId, Guid chapterId, CancellationToken ct)
    {
        if (!ProjectRequesterIdentity.TryRead(User, out var who) || who is not Guid owner)
            return Unauthorized(ApiResponse<Status>.Fail("请使用本项目个人账号。"));
        var target = await Target(owner, projectId, chapterId, ct);
        if (target is null) return NotFound(ApiResponse<Status>.Fail("非本机首案范围。"));
        Guid? request = null;
        if (Request.Query.Count > 0)
        {
            if (Request.Query.Count != 1 || !Request.Query.TryGetValue("requestId", out var val) || val.Count != 1 ||
                !Guid.TryParseExact(val[0], "D", out var id) || id == Guid.Empty)
                return UnprocessableEntity(ApiResponse<Status>.Fail("仅核查原请求编号。"));
            request = id;
        }
        try
        {
            var pin = NativeFirstCaseApproval.ReadRetainedAdmission(chapterId);
            if (pin is not null)
            {
                if (!MatchesTarget(pin, owner, projectId, target) || (request is not null && request != pin.RequestId))
                    return Conflict(ApiResponse<Status>.Fail("原首案绑定不匹配，仅核查原请求。"));
                var original = await FindNativeRequest(owner, projectId, chapterId, pin.RequestId, ct);
                if (original is null || !MatchesOriginal(pin, original))
                    return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "held", pin)));
                var readback = await ReadOriginalStatusAsync(original, target.Chapter, pin, ct);
                return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, readback.State, pin) with
                    { ReceiptState = readback.Receipt, CostState = readback.Cost }));
            }
            // A previous task without admissible independent proof is never a new opportunity.
            if (request is not null || await db.BackgroundTasks.AsNoTracking().AnyAsync(
                t => t.StoryProjectId == projectId && t.ChapterId == chapterId, ct))
                return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "held")));
            if (!NativeFirstCaseApproval.IsConfigured)
                return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "notReady")));
            var a = NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
            if (!MatchesTarget(a.Binding, owner, projectId, target) || target.Chapter.Version != a.Value.ChapterVersion ||
                a.AdmissionExists() || await a.VerifyAsync(db, false, ct) is not { } verified || !await a.VerifyContinuationPreflightAsync(verified,templates,renderer,tokens,ct))
                return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "notReady")));
            a.VerifyBudgetPrefix(0);
            return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "ready", a.Binding)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is LocalDotHoldException or JsonException or IOException or System.Data.Common.DbException)
        { return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "held"))); }
    }

    public sealed record RequestStatus(Guid RequestId, Guid TaskId, string Outcome, string FeeState,
        string Qualification, string ReceiptState);

    private sealed record OriginalStatus(string State, string Receipt, string Cost);

    private async Task<OriginalStatus> ReadOriginalStatusAsync(BackgroundTaskRecord task, Chapter chapter,
        NativeFirstCaseApproval.Admission? pin, CancellationToken ct)
    {
        if (pin is null) return new("held", "unconfirmed", "unknown");

        var (receipt, disposition) = await tasks.DescribeNativeReceiptAsync(task,
            chapter.Version == pin.ChapterVersion ? pin : null, ct);
        if (disposition == LocalDotPhases.NativeReceiptDisposition.Held)
            return new("held", "consumptionPending", "unknown");

        if (task.Status is BackgroundTaskStatus.Pending or BackgroundTaskStatus.Running)
        {
            if (disposition is not (LocalDotPhases.NativeReceiptDisposition.AwaitingWriter or LocalDotPhases.NativeReceiptDisposition.Consumed) ||
                !await HasOriginalQueueActivityAsync(task, pin, ct))
                return new("held", "unconfirmed", "unknown");
            return new(task.Status == BackgroundTaskStatus.Pending ? "pending" : "running",
                receipt.ReceiptState ?? "unconfirmed", receipt.CostState ?? "unknown");
        }

        var state = task.Status == BackgroundTaskStatus.Completed && chapter.LastDraftTaskId == task.Id &&
                    receipt.ReceiptState == "saved"
            ? await PublicationStatus(pin.OwnerId, chapter, ct)
            : "held";
        return new(state, receipt.ReceiptState is null or "received" ? "unconfirmed" : receipt.ReceiptState,
            receipt.CostState ?? "unknown");
    }

    private static readonly TimeSpan WorkerHeartbeatWindow = new BackgroundJobServerOptions().ServerTimeout;

    private async Task<bool> HasOriginalQueueActivityAsync(BackgroundTaskRecord task,
        NativeFirstCaseApproval.Admission pin, CancellationToken ct)
    {
        // Do not search storage by project, method text or request when the original id was never persisted.
        if (!long.TryParse(task.HangfireJobId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;
        var now = DateTime.UtcNow;
        var started = task.Status == BackgroundTaskStatus.Running ? task.StartedAt : task.CreatedAt;
        var timeout = task.Status == BackgroundTaskStatus.Running ? ChapterDraftTracker.RunTimeout : ChapterDraftTracker.QueueTimeout;
        if (started is null || started > now || now - started >= timeout)
            return false;

        try
        {
            var approval = NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
            if (approval.IsSyntheticRetry || approval.Binding != pin || !approval.MatchesSealedAdmission() ||
                HttpContext.RequestServices.GetService<JobStorage>() is not { } storage)
                return false;

            using var connection = storage.GetConnection();
            var jobData = connection.GetJobData(task.HangfireJobId!);
            if (jobData?.Job is not { } job || job.Type != typeof(ChapterDraftJob) ||
                job.Method.Name != nameof(ChapterDraftJob.ExecuteNativeFirstCaseAsync) || job.Args.Count != 6 ||
                !Equals(job.Args[0], pin.TaskId) || !Equals(job.Args[1], pin.ProjectId) ||
                !Equals(job.Args[2], pin.ChapterId) || !Equals(job.Args[3], pin.RunId) ||
                !Equals(job.Args[4], pin.ApprovalSha256))
                return false;

            var queued = jobData.State == EnqueuedState.StateName && task.Status == BackgroundTaskStatus.Pending;
            if (!queued && jobData.State != ProcessingState.StateName)
                return false;

            var heartbeatSince = now - WorkerHeartbeatWindow;
            var active = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM hangfire.job j
                    JOIN hangfire.state s ON s.id = j.stateid AND s.jobid = j.id AND s.name = j.statename
                    JOIN hangfire.jobqueue q ON q.jobid = j.id
                    WHERE j.id = {id} AND s.name = {jobData.State} AND
                        (({queued} AND q.fetchedat IS NULL) OR
                         (NOT {queued} AND q.fetchedat IS NOT NULL AND EXISTS (
                            SELECT 1 FROM hangfire.server h WHERE h.id = (s.data ->> 'ServerId')
                                AND h.lastheartbeat > {heartbeatSince} AND h.lastheartbeat <= clock_timestamp())))
                ) AS "Value"
                """).SingleAsync(ct);
            return active && await approval.VerifyAsync(db, false, ct) is not null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is
            LocalDotHoldException or JobLoadException or JsonException or IOException or UnauthorizedAccessException
            or System.Data.Common.DbException or InvalidOperationException or FormatException)
        { return false; }
    }

    [HttpGet("requests/{requestId:guid}")]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<RequestStatus>>> ReadRequest(Guid projectId, Guid chapterId,
        Guid requestId, CancellationToken ct)
    {
        if (!ProjectRequesterIdentity.TryRead(User, out var who) || who is not Guid owner)
            return Unauthorized(ApiResponse<RequestStatus>.Fail("请使用本项目个人账号。"));
        if (requestId == Guid.Empty || Request.Query.Count != 0)
            return UnprocessableEntity(ApiResponse<RequestStatus>.Fail("仅核查原请求编号。"));
        var target = await Target(owner, projectId, chapterId, ct);
        if (target is null || await FindNativeRequest(owner, projectId, chapterId, requestId, ct) is not { } task)
            return NotFound(ApiResponse<RequestStatus>.Fail("未找到本章对应的原请求。"));

        var fee = "unknown";
        var qualification = "blocked";
        var chapter = target.Chapter;
        var pin = NativeFirstCaseApproval.ReadRetainedAdmission(task.Id);
        var bound = pin is not null && MatchesTarget(pin, owner, projectId, target) && MatchesOriginal(pin, task);
        var readback = await ReadOriginalStatusAsync(task, chapter, bound ? pin : null, ct);
        var receiptState = readback.Receipt == "consumptionPending" ? "received" : readback.Receipt;
        var outcome = readback.State switch
        {
            "pending" or "running" => "inFlight",
            "candidateReady" => "recoverable",
            "published" => "published",
            _ when readback.Receipt == "consumptionPending" => "consumptionPending",
            _ => "unconfirmed"
        };
        if (bound && task is { Status: BackgroundTaskStatus.Failed, StartedAt: null, FinishedAt: not null,
                    FailureCode: "QUEUE_TIMEOUT" or "ENQUEUE_INTERRUPTED" } &&
                 readback.Cost == "notStarted" && receiptState == "missing")
        {
            outcome = "notSent";
            fee = "noCharge";
            if (task.ChapterVersion == chapter.Version && chapter.LastDraftTaskId is null &&
                chapter.DraftText is null && chapter.FinalText is null &&
                !await db.BackgroundTasks.AsNoTracking().AnyAsync(t => t.StoryProjectId == projectId &&
                    t.ChapterId == chapterId && t.Id != task.Id, ct) &&
                await VerifyOriginalApprovalAsync(pin!, ct))
                qualification = "approvalRequired";
        }

        return Ok(ApiResponse<RequestStatus>.Ok(new(requestId, task.Id, outcome, fee, qualification, receiptState)));
    }

    private async Task<bool> VerifyOriginalApprovalAsync(NativeFirstCaseApproval.Admission pin, CancellationToken ct)
    {
        try
        {
            if (!NativeFirstCaseApproval.IsConfigured || !LocalDotPhases.Enabled) return false;
            var approval = NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
            return approval.Binding == pin && approval.MatchesSealedAdmission() &&
                await approval.VerifyAsync(db, false, ct) is { } chapter &&
                await approval.VerifyContinuationPreflightAsync(chapter, templates, renderer, tokens, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is LocalDotHoldException or JsonException or
            IOException or UnauthorizedAccessException or System.Data.Common.DbException)
        { return false; }
    }

    private async Task<string> PublicationStatus(Guid owner, Chapter c, CancellationToken ct)
    {
        var r = new ChapterResponse { Id = c.Id, StoryProjectId = c.StoryProjectId,
            StoryOutlineId = c.StoryOutlineId, Number = c.Number, LastDraftTaskId = c.LastDraftTaskId,
            AdoptionVersion = c.Version, DraftText = c.DraftText, FinalText = c.FinalText,
            IdentityPolicy=ChapterIdentityPolicy.Read(c.IdentityPolicyJson),DraftSummary=c.DraftSummary,
            DraftTextHash = c.DraftText is null ? null : ChapterStoryText.Fingerprint(c.DraftText) };
        return await StagedDerivedPublication.ReadStateAsync(db, owner, r, ct) switch
        { "ready" => "candidateReady", "savedUnpublished" => "draftSaved", "published" => "published", "pending" => "running", _ => "held" };
    }

    public sealed record Submission(Guid RunId, Guid RequestId, Guid TaskId, uint ApprovedChapterVersion, string ApprovalSha256);
    private static bool TrySubmission(JsonElement body, out Submission? value)
    {
        value = null;
        if (body.ValueKind != JsonValueKind.Object) return false;
        try
        {
            var names = body.EnumerateObject().Select(p => p.Name).ToArray();
            if (names.Length != 5 || !names.Order(StringComparer.Ordinal).SequenceEqual(
                new[] {"approvalSha256","approvedChapterVersion","requestId","runId","taskId"})) return false;
            value = body.Deserialize<Submission>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return value is not null && value.RunId != Guid.Empty && value.RequestId != Guid.Empty &&
                value.TaskId != Guid.Empty && value.ApprovedChapterVersion > 0 &&
                value.ApprovalSha256 is { Length: 64 } && value.ApprovalSha256.All(char.IsAsciiHexDigitLower);
        }
        catch (JsonException) { return false; }
    }

    [HttpPost]
    [SkipLlmPreference]
    [RequestSizeLimit(1024)]
    public async Task<ActionResult<ApiResponse<Status>>> Submit(Guid projectId, Guid chapterId,
        [FromBody] JsonElement body, CancellationToken ct)
    {
        if (!ProjectRequesterIdentity.TryRead(User, out var who) || who is not Guid owner)
            return Unauthorized(ApiResponse<Status>.Fail("请使用本项目个人账号。"));
        var target = await Target(owner, projectId, chapterId, ct);
        if (target is null) return NotFound(ApiResponse<Status>.Fail("非本机首案范围。"));
        if (Request.Query.Count != 0 || !TrySubmission(body, out var pin) || pin is null)
            return UnprocessableEntity(ApiResponse<Status>.Fail("只接受已固定的首案原任务编号与版本。"));
        if (!NativeFirstCaseApproval.IsConfigured || !LocalDotPhases.Enabled || NativeFirstCaseApproval.SyntheticRetryConfigured)
            return Conflict(ApiResponse<Status>.Fail("首案当前未批准生成。"));
        try
        {
            var a = NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
            if (!MatchesTarget(a.Binding, owner, projectId, target) || pin.RunId != a.Value.RunId ||
                pin.RequestId != a.Value.RequestId || pin.TaskId != a.Value.TaskId ||
                pin.ApprovedChapterVersion != a.Value.ChapterVersion || pin.ApprovalSha256 != a.Sha256 ||
                a.AdmissionExists() || await db.BackgroundTasks.AsNoTracking().AnyAsync(t =>
                    t.StoryProjectId == projectId && t.ChapterId == chapterId, ct) ||
                await a.VerifyAsync(db, false, ct) is not { } chapter || !await a.VerifyContinuationPreflightAsync(chapter,templates,renderer,tokens,ct))
                return Conflict(ApiResponse<Status>.Fail("不能确认新的首案首次请求；仅查看原任务。"));
            // First atomic independent admission marker. Failure after this marker cannot be replayed.
            a.VerifyBudgetPrefix(0);
            a.SealAdmission();
            var (task, created) = await tasks.CreateAsync(chapter, owner, pin.RequestId, ct, initialProvider: LocalDotPhases.Provider);
            if (!created || !a.MatchesTask(task))
                return Conflict(ApiResponse<Status>.Fail("原首案任务未确认；不要重新提交。"));
            var job = jobs.Enqueue<ChapterDraftJob>(x => x.ExecuteNativeFirstCaseAsync(task.Id, projectId, chapterId, a.Value.RunId,a.Sha256,CancellationToken.None));
            if (string.IsNullOrWhiteSpace(job)) throw new LocalDotHoldException();
            await tasks.SetJobIdAsync(task.Id, job, CancellationToken.None);
            return Accepted(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "pending", a.Binding)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is
            LocalDotHoldException or JsonException or IOException or UnauthorizedAccessException or
            System.Data.Common.DbException or InvalidOperationException)
        { return Conflict(ApiResponse<Status>.Fail("首案首次任务状态未确认；只查询原请求，不重新提交。")); }
    }
}
