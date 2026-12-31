using MuseSpace.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MuseSpace.Application.Services.Story;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Contracts.Common;
using Hangfire;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Llm;
using System.Security.Claims;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using System.Diagnostics;
using System.Text.Json;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Api.Controllers;

[ApiController]
[Route("api/projects/{projectId:guid}/chapters")]
public class ChaptersController : ControllerBase
{
    private readonly ChapterAppService _service;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly ChapterDraftTracker _draftTasks;
    private readonly ILogger<ChaptersController> _logger;

    public ChaptersController(ChapterAppService service, IBackgroundJobClient backgroundJobs,
        ChapterDraftTracker draftTasks, ILogger<ChaptersController> logger)
    {
        _service = service;
        _backgroundJobs = backgroundJobs;
        _draftTasks = draftTasks;
        _logger = logger;
    }

    private MuseSpaceDbContext PublicationDb => HttpContext.RequestServices.GetRequiredService<MuseSpaceDbContext>();
    private bool PrivatePublicationHost => HttpContext.RequestServices.GetRequiredService<IHostEnvironment>()
        .IsEnvironment("DotCloudPrivate");
    private Task<bool> IsStagedChapter(Guid projectId, Guid chapterId, CancellationToken ct = default)
        => StagedDerivedPublication.IsManagedChapterAsync(PublicationDb, projectId, chapterId, ct);

    private async Task ProjectManagedPublicationAsync(ChapterResponse chapter, CancellationToken ct)
    {
        chapter.ManagedPublication = await IsStagedChapter(chapter.StoryProjectId, chapter.Id, ct);
        var protectedDraft = await StagedDerivedPublication.UsesManagedDraftEvidenceAsync(PublicationDb, chapter, ct);
        if (!protectedDraft)
            return;

        chapter.ManagedPublication = true;
        Response.Headers.CacheControl = "no-store";
        var owner = CurrentUserId;
        chapter.ManagedPublicationState = owner.HasValue
            ? await StagedDerivedPublication.ReadStateAsync(PublicationDb, owner.Value, chapter, ct)
            : "held";
        chapter.ManagedPublicationCanAdopt = chapter.ManagedPublicationState == "ready" &&
            (chapter.IdentityPolicy?.Version != 2 || RoleScope(chapter.StoryProjectId, chapter.StoryOutlineId) ||
                (chapter.FirstCaseNativeRoleEvidence && owner is Guid nativeOwner &&
                    NativeFirstCaseApproval.IsRoleAdmission(nativeOwner, chapter.StoryProjectId,
                        chapter.StoryOutlineId, chapter.Id, chapter.Number))) &&
            PrivatePublicationHost &&
            HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("DotCloud:AdoptionOnly");

        var published = chapter.ManagedPublicationState == "published";
        if (chapter.ManagedPublicationState is "ready" or "savedUnpublished" ||
            (published && chapter.DraftText == chapter.FinalText))
            return;

        chapter.ProtectedDraftWithheld = true;
        chapter.DraftText = null;
        chapter.DraftSummary = null;
        chapter.DraftTextHash = null;
        chapter.DraftContinuation = null;
        if (!published)
            chapter.FinalText = null;
    }

    private async Task<bool> IsRolePrototypeChapter(Guid project,Guid chapter,CancellationToken ct=default)
        => ChapterIdentityPolicy.Read((await _draftTasks.ReadChapterAsync(project,chapter,ct))?.IdentityPolicyJson) is {Version:2};

    private Task<bool> RoleProjectAsync(Guid project,CancellationToken ct) =>
        PublicationDb.Chapters.AnyAsync(c=>c.StoryProjectId==project&&c.IdentityPolicyJson!=null&&c.IdentityPolicyJson.StartsWith("{\"version\":2,"),ct);

    private bool RoleScope(Guid project,Guid outline) => User.IsInRole("User")&&CurrentUserId is Guid owner&&
        LocalIdentityPolicyPin.RoleLifecycleMatches(owner,project,outline);

    private async Task<bool> CanConfigureRolePrototype(Guid project,Guid chapter,CancellationToken ct)
    {
        if(PrivatePublicationHost||!User.IsInRole("User")||CurrentUserId is not Guid owner)return false;
        var native=await IsNativeFirstCase(project,chapter,ct);
        var c=await PublicationDb.Chapters.AsNoTracking().SingleOrDefaultAsync(c=>c.Id==chapter&&c.StoryProjectId==project&&
            c.Status==ChapterStatus.Planned&&c.DraftText==null&&c.FinalText==null&&c.DraftSummary==null&&c.LastDraftTaskId==null&&
            PublicationDb.StoryProjects.Any(p=>p.Id==project&&p.UserId==owner)&&
            PublicationDb.StoryOutlines.Any(o=>o.Id==c.StoryOutlineId&&o.StoryProjectId==project&&o.Mode==GenerationMode.Original&&o.SourceNovelId==null&&o.PreviousOutlineId==null)&&
            !PublicationDb.BackgroundTasks.Any(t=>t.ChapterId==chapter),ct);
        if(c is null||NativeFirstCaseApproval.PreparedIds(project).Outline==c.StoryOutlineId&&!native)return false;
        if(native)
        {
            if(LocalIdentityPolicyPin.RoleLifecycleRequested||!LocalIdentityPolicyPin.NativeRoleSetupMatches(owner,project,c.StoryOutlineId,chapter))return false;
            if(c.Number==1)return !await PublicationDb.Chapters.AnyAsync(other=>other.StoryProjectId==project&&other.Id!=chapter,ct);
            return c.Number is >=2 and <=8&&ChapterIdentityPolicy.Read(c.IdentityPolicyJson) is {Version:2} inherited&&
                await StagedDerivedPublication.ValidateRolePriorChainAsync(PublicationDb,owner,project,c.StoryOutlineId,chapter,c.Number,inherited,ct);
        }
        if(!LocalIdentityPolicyPin.SetupMatches(owner,project,chapter))return false;
        if(c.Number==1)
            return (!LocalIdentityPolicyPin.RoleLifecycleRequested||RoleScope(project,c.StoryOutlineId))&&
                !await PublicationDb.Chapters.AnyAsync(other=>other.StoryProjectId==project&&other.Id!=chapter,ct);
        return RoleScope(project,c.StoryOutlineId)&& c.Number is >=2 and <=8 &&
            ChapterIdentityPolicy.Read(c.IdentityPolicyJson) is {Version:2} current&&
            await StagedDerivedPublication.ValidateRolePriorChainAsync(PublicationDb,owner,project,c.StoryOutlineId,chapter,c.Number,current,ct);
    }

    private async Task<bool> NativeRolePageAsync(ChapterResponse result,CancellationToken ct)
    {
        if(!result.FirstCaseNativeDraft||!User.IsInRole("User")||CurrentUserId is not Guid owner)return false;
        try
        {
            if(LocalIdentityPolicyPin.NativeRoleSetupMatches(owner,result.StoryProjectId,result.StoryOutlineId,result.Id)||
               NativeFirstCaseApproval.IsRoleAdmission(owner,result.StoryProjectId,result.StoryOutlineId,result.Id,result.Number)||
               LocalIdentityPolicyPin.NativeRoleExecution(result.StoryProjectId,result.StoryOutlineId,result.Id,result.Number)&&LocalDotPhases.ReadScope()?.Owner==owner)
                return true;
            return result.IdentityPolicy?.Version==2&&result.Number>1&&
                await NextChapterPlacement.VerifyRoleChildAsync(PublicationDb,owner,result.StoryProjectId,result.StoryOutlineId,result.Id,result.Number,ct);
        }
        catch(Exception ex) when(ex is LocalDotHoldException or IOException or UnauthorizedAccessException or JsonException){return false;}
    }
    private async Task ReadRoleControlsAsync(ChapterResponse result,CancellationToken ct)
    {
        result.FirstCaseNativeRoleEvidence=await NativeRolePageAsync(result,ct);
        if(result.IdentityPolicy?.Version!=2||(!RoleScope(result.StoryProjectId,result.StoryOutlineId)&&!result.FirstCaseNativeRoleEvidence)||CurrentUserId is not Guid owner)return;
        result.RoleContinuationEnabled=true;
        if(!await PublicationDb.StoryProjects.AnyAsync(p=>p.Id==result.StoryProjectId&&p.UserId==owner,ct)){result.RoleContinuationEnabled=false;return;}
        var selection=await StagedDerivedPublication.ReadRoleSelectionIdAsync(PublicationDb,owner,result.StoryProjectId,result.StoryOutlineId,result.Id,ct);
        result.RoleSelectionId=selection;
        if(selection is null||result.Number>=8)return;
        var next=await PublicationDb.Chapters.AsNoTracking().SingleOrDefaultAsync(c=>c.StoryProjectId==result.StoryProjectId&&c.StoryOutlineId==result.StoryOutlineId&&c.Number==result.Number+1,ct);
        if(next is not null)
        {
            if(await NextChapterPlacement.VerifyRoleChildAsync(PublicationDb,owner,result.StoryProjectId,result.StoryOutlineId,next.Id,next.Number,ct))
                result.RoleContinuationNextChapterId=next.Id;
            return;
        }
        var cfg=HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        if(!PrivatePublicationHost||!cfg.GetValue<bool>("DotCloud:PlacementOnly")||
           result.FirstCaseNativeDraft&&!cfg.GetValue<bool>("FirstCaseNativeDraft:RolePlacementEnabled"))return;
        NextChapterPlacement.Scope? pin;
        try {pin=NextChapterPlacement.ReadScope(true,key=>cfg["DotCloud:Placement"+key],DateTimeOffset.UtcNow);}
        catch(InvalidOperationException){return;}
        result.RoleContinuationCanPlaceNext=pin is not null&&pin.Owner==owner&&pin.Project==result.StoryProjectId&&
            pin.Outline==result.StoryOutlineId&&pin.PreviousChapter==result.Id&&pin.PreviousTask==result.LastDraftTaskId&&
            pin.PreviousVersion==result.AdoptionVersion&&pin.PreviousFinalSha==result.DraftTextHash;
    }

    private async Task<bool> IsNativeFirstCase(Guid project, Guid chapter, CancellationToken ct)
        => await NativeFirstCaseScope.ReadAsync(PublicationDb,
            HttpContext.RequestServices.GetRequiredService<IConfiguration>(), CurrentUserId, project, chapter, ct) is not null;

    private Guid? CurrentUserId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpPost]
    public async Task<ActionResult<ApiResponse<ChapterResponse>>> Create(
        Guid projectId, [FromBody] CreateChapterRequest request, CancellationToken cancellationToken)
    {
        if (HttpContext.Items.TryGetValue(NextChapterPlacement.ContextScope, out var scoped)
            && scoped is NextChapterPlacement.Scope pin)
        {
            if (!PrivatePublicationHost || !User.IsInRole("User") || CurrentUserId is not Guid owner || owner != pin.Owner)
                return Unauthorized(ApiResponse<ChapterResponse>.Fail("当前作者不在本次章节范围"));
            try
            {
                var placed = await NextChapterPlacement.PlaceAsync(PublicationDb, pin, owner, projectId,
                    request, cancellationToken);
                return placed is null ? Conflict(ApiResponse<ChapterResponse>.Fail("当前前章或新增结果待核；请只查看本纲"))
                    : Ok(ApiResponse<ChapterResponse>.Ok(placed));
            }
            catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException or JsonException
                or IOException or UnauthorizedAccessException or MuseSpace.Infrastructure.Llm.LocalDotHoldException)
            {
                return Conflict(ApiResponse<ChapterResponse>.Fail("新增结果未确认；请只查看本纲，不要重发"));
            }
        }
        if (PrivatePublicationHost) return StatusCode(405, ApiResponse<ChapterResponse>.Fail("未启用本章放置窗口"));
        if(await RoleProjectAsync(projectId,cancellationToken))return Conflict(ApiResponse<ChapterResponse>.Fail("受保护角色线只能从已选前章放置下一章。"));
        var result = await _service.CreateAsync(projectId, request, cancellationToken);
        return Ok(ApiResponse<ChapterResponse>.Ok(result));
    }

    [HttpPost("{chapterId:guid}/place-next-role-chapter")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterResponse>>> PlaceNextRoleChapter(Guid projectId,Guid chapterId,
        [FromBody] RoleNextPlacementRequest request,CancellationToken ct)
    {
        if(!PrivatePublicationHost||!User.IsInRole("User")||CurrentUserId is not Guid owner||
            !HttpContext.Items.TryGetValue(NextChapterPlacement.ContextScope,out var value)||value is not NextChapterPlacement.Scope pin||
            pin.Owner!=owner||pin.Project!=projectId||pin.PreviousChapter!=chapterId||
            !NextChapterPlacement.MatchesRoleRequest(pin,request))
            return Conflict(ApiResponse<ChapterResponse>.Fail("未获本次角色线放置授权。"));
        var cfg=HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var nativeRole=cfg.GetValue<bool>("FirstCaseNativeDraft:RolePlacementEnabled")&&
           await IsNativeFirstCase(projectId,chapterId,ct)&&NativeFirstCaseApproval.IsRoleAdmission(owner,projectId,pin.Outline,chapterId,pin.Number-1);
        if(!nativeRole&&!RoleScope(projectId,pin.Outline))return Conflict(ApiResponse<ChapterResponse>.Fail("本章不在明确角色放置范围。"));
        try
        {
            var placed=await NextChapterPlacement.PlaceAsync(PublicationDb,pin,owner,projectId,
                new CreateChapterRequest{Number=pin.Number,StoryOutlineId=pin.Outline,Title=request.Title,Goal=request.Goal,Summary=request.Summary},ct,request.ExpectedSelectionId,nativeRole);
            return placed is null?Conflict(ApiResponse<ChapterResponse>.Fail("当前前章选择或放置结果待核，不得重新提交。")):
                Ok(ApiResponse<ChapterResponse>.Ok(placed));
        }
        catch(Exception ex) when(ex is DbUpdateException or System.Data.Common.DbException or JsonException or IOException or UnauthorizedAccessException or LocalDotHoldException)
        {return Conflict(ApiResponse<ChapterResponse>.Fail("放置结果待核，不得重新提交。"));}
    }

    [HttpGet]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<List<ChapterResponse>>>> GetAll(
        Guid projectId,
        [FromQuery] Guid? storyOutlineId,
        CancellationToken cancellationToken)
    {
        var result = await _service.GetByProjectAsync(projectId, storyOutlineId, cancellationToken);
        foreach (var c in result)
        {
            c.FirstCaseNativeDraft = await IsNativeFirstCase(projectId, c.Id, cancellationToken);
            c.RolePrototypeConfigurable = await CanConfigureRolePrototype(projectId,c.Id,cancellationToken);
            await ReadRoleControlsAsync(c,cancellationToken);
            await ProjectManagedPublicationAsync(c, cancellationToken);
        }
        return Ok(ApiResponse<List<ChapterResponse>>.Ok(result));
    }

    [HttpGet("{chapterId:guid}")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterResponse>>> GetById(
        Guid projectId, Guid chapterId, CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        var result = await _service.GetByIdAsync(projectId, chapterId, cancellationToken);
        Response.Headers.Append("Server-Timing",
            FormattableString.Invariant($"chapter;dur={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1}"));
        if (result is null) return NotFound(ApiResponse<ChapterResponse>.Fail("Chapter not found"));
        // An expired writer approval suppresses write eligibility, not the owner's chapter read.
        LocalDotPhases.Scope? activeScope = null;
        try { activeScope = LocalDotPhases.ReadScope(); }
        catch (LocalDotHoldException) { }
        result.PrivateSingleSubmit = activeScope is { } pin &&
            CurrentUserId == pin.Owner && result.Id == pin.Chapter && result.StoryProjectId == pin.Project && result.StoryOutlineId == pin.Outline;
        if (result.IdentityPolicy?.Version!=2 && PrivatePublicationHost && User.IsInRole("User") && CurrentUserId is Guid recoveryOwner &&
            activeScope is { } recoveryScope && recoveryScope.Owner == recoveryOwner &&
            recoveryScope.Project == projectId && recoveryScope.Chapter == chapterId &&
            LocalDotPhases.ReadRecovery(recoveryScope) is { } recovery)
        {
            try
            {
                if (await ChapterDraftRecovery.CanBeginAsync(PublicationDb, recoveryScope, recovery, recoveryOwner, cancellationToken))
                {
                    result.PrivateRecoveryParentTaskId = recovery.ParentTask;
                    result.PrivateRecoveryChapterVersion = recoveryScope.Version;
                }
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or UnauthorizedAccessException
                or JsonException or LocalDotHoldException)
            {
                // No eligibility when the proof cannot be checked; normal chapter read remains safe.
            }
        }
        result.FirstCaseNativeDraft = await IsNativeFirstCase(projectId, chapterId, cancellationToken);
        result.RolePrototypeConfigurable = await CanConfigureRolePrototype(projectId,chapterId,cancellationToken);
        await ReadRoleControlsAsync(result,cancellationToken);
        await ProjectManagedPublicationAsync(result, cancellationToken);
        return Ok(ApiResponse<ChapterResponse>.Ok(result));
    }

    [HttpDelete("{chapterId:guid}")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(
        Guid projectId, Guid chapterId, CancellationToken cancellationToken)
    {
        if(await RoleProjectAsync(projectId,cancellationToken))return Conflict(ApiResponse<bool>.Fail("角色线不可删除或重排。"));
        var deleted = await _service.DeleteAsync(projectId, chapterId, cancellationToken);
        if (!deleted) return NotFound(ApiResponse<bool>.Fail("Chapter not found"));
        return Ok(ApiResponse<bool>.Ok(true));
    }

    /// <summary>批量删除章节（级联删除关联 Scene / 草稿 / 定稿）。</summary>
    [HttpPost("batch-delete")]
    public async Task<ActionResult<ApiResponse<int>>> BatchDelete(
        Guid projectId, [FromBody] BatchDeleteChaptersRequest request, CancellationToken cancellationToken)
    {
        if(await RoleProjectAsync(projectId,cancellationToken))return Conflict(ApiResponse<int>.Fail("角色线不可删除或重排。"));
        var count = await _service.BatchDeleteAsync(projectId, request.ChapterIds, cancellationToken);
        return Ok(ApiResponse<int>.Ok(count));
    }

    /// <summary>
    /// 批量重排章节编号，按请求中 ChapterIds 顺序赋值 Number（默认从 1 起）。
    /// 用于消除删除章节后编号出现空洞的情况。
    /// </summary>
    [HttpPost("batch-reorder")]
    public async Task<ActionResult<ApiResponse<int>>> BatchReorder(
        Guid projectId, [FromBody] BatchReorderChaptersRequest request, CancellationToken cancellationToken)
    {
        if(await RoleProjectAsync(projectId,cancellationToken))return Conflict(ApiResponse<int>.Fail("角色线不可删除或重排。"));
        var count = request.StoryOutlineId.HasValue
            ? await _service.BatchReorderAsync(
                projectId, request.StoryOutlineId.Value, request.ChapterIds, request.StartNumber, cancellationToken)
            : await _service.BatchReorderAsync(
                projectId, request.ChapterIds, request.StartNumber, cancellationToken);
        return Ok(ApiResponse<int>.Ok(count));
    }

    [HttpPut("{chapterId:guid}")]
    public async Task<ActionResult<ApiResponse<ChapterResponse>>> Update(
        Guid projectId, Guid chapterId, [FromBody] UpdateChapterRequest request, CancellationToken cancellationToken)
    {
        if (request.IdentityPolicy is not null || request.IdentityPolicyExpectedChapterVersion is not null)
        {
            if (PrivatePublicationHost || !User.IsInRole("User") || CurrentUserId is not Guid owner)
                return Forbid();
            if (!ChapterIdentityPolicy.Valid(request.IdentityPolicy) || request.IdentityPolicyExpectedChapterVersion is not uint version ||
                request.Title is not null || request.Goal is not null || request.Summary is not null || request.DraftText is not null ||
                request.FinalText is not null || request.Status is not null || request.AllowedRevealLevel is not null ||
                request.Conflict is not null || request.EmotionCurve is not null || request.KeyCharacterIds is not null || request.MustIncludePoints is not null)
                return BadRequest(ApiResponse<ChapterResponse>.Fail("身份确认必须是单独的、结构合法的当前版本保存"));
            var isRolePrototype = request.IdentityPolicy!.Version == 2;
            if(isRolePrototype && !await CanConfigureRolePrototype(projectId,chapterId,cancellationToken))
                return Conflict(ApiResponse<ChapterResponse>.Fail("角色ID原型仅适用于普通空白首章，不能改写既有首案授权。"));
            var target=await PublicationDb.Chapters.AsNoTracking().SingleOrDefaultAsync(c=>c.StoryProjectId==projectId&&c.Id==chapterId,cancellationToken);
            var roleLifecycle=isRolePrototype&&target is not null&&(RoleScope(projectId,target.StoryOutlineId)||
                await IsNativeFirstCase(projectId,chapterId,cancellationToken)&&LocalIdentityPolicyPin.NativeRoleSetupMatches(owner,projectId,target.StoryOutlineId,chapterId));
            if(roleLifecycle&&!await StagedDerivedPublication.ValidateRolePriorChainAsync(PublicationDb,owner,projectId,target!.StoryOutlineId,chapterId,target.Number,request.IdentityPolicy!,cancellationToken))
                return Conflict(ApiResponse<ChapterResponse>.Fail("角色身份或已选前章绑定不一致。"));
            var serialized=ChapterIdentityPolicy.Serialize(request.IdentityPolicy!);
            var updated=await PublicationDb.Chapters.Where(c=>c.Id==chapterId&&c.StoryProjectId==projectId&&c.Version==version&&
                c.Status==ChapterStatus.Planned&&c.DraftText==null&&c.FinalText==null&&c.LastDraftTaskId==null&&
                (!isRolePrototype || ((c.Number==1||roleLifecycle)&&c.DraftSummary==null&&
                    PublicationDb.StoryOutlines.Any(o=>o.Id==c.StoryOutlineId&&o.StoryProjectId==projectId&&o.Mode==GenerationMode.Original&&o.SourceNovelId==null&&o.PreviousOutlineId==null)&&
                    (roleLifecycle||!PublicationDb.Chapters.Any(other=>other.StoryProjectId==projectId&&other.Id!=chapterId))))&&
                (isRolePrototype||c.IdentityPolicyJson==null||!c.IdentityPolicyJson.StartsWith("{\"version\":2,"))&&
                PublicationDb.StoryProjects.Any(p=>p.Id==projectId&&p.UserId==owner)&&
                !PublicationDb.BackgroundTasks.Any(t=>t.ChapterId==chapterId))
                .ExecuteUpdateAsync(set=>set.SetProperty(c=>c.IdentityPolicyJson,serialized).SetProperty(c=>c.IdentityPolicyStale,false),cancellationToken);
            if(updated!=1)return Conflict(ApiResponse<ChapterResponse>.Fail("身份确认范围、章版本或任务状态已变化"));
            var saved=await _service.GetByIdAsync(projectId,chapterId,cancellationToken);
            if(saved is null)return Conflict(ApiResponse<ChapterResponse>.Fail("身份确认结果不可读"));
            saved.FirstCaseNativeDraft=await IsNativeFirstCase(projectId,chapterId,cancellationToken);
            saved.RolePrototypeConfigurable=await CanConfigureRolePrototype(projectId,chapterId,cancellationToken);
            await ReadRoleControlsAsync(saved,cancellationToken);
            return Ok(ApiResponse<ChapterResponse>.Ok(saved));
        }
        if(await IsRolePrototypeChapter(projectId,chapterId,cancellationToken) &&
            (!await CanConfigureRolePrototype(projectId,chapterId,cancellationToken)||await PublicationDb.BackgroundTasks.AnyAsync(t=>t.ChapterId==chapterId,cancellationToken)||request.DraftText is not null||request.FinalText is not null||request.Status.HasValue||request.Conflict is not null||
             request.EmotionCurve is not null||request.KeyCharacterIds is not null||request.MustIncludePoints is not null||request.AllowedRevealLevel is not null))
            return Conflict(ApiResponse<ChapterResponse>.Fail("角色ID原型只允许确认本章目标/概要和身份合同；不允许旧修订、采用或计划补写。"));
        if ((request.DraftText is not null || request.FinalText is not null || request.Status.HasValue) &&
            (PrivatePublicationHost || await NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,projectId,cancellationToken) || await IsStagedChapter(projectId, chapterId, cancellationToken)))
            return Conflict(ApiResponse<ChapterResponse>.Fail("受控草稿只能由当前版本的正常采用发布"));
        // round4 字数区间校验：无效区间返回400而非静默落库/500
        if (request.TargetWordCountMin is < 1 || request.TargetWordCountMax is < 1
            || (request.TargetWordCountMin is { } wMin && request.TargetWordCountMax is { } wMax && wMin > wMax))
            return BadRequest(ApiResponse<ChapterResponse>.Fail("目标字数区间无效：下限须为正数且不大于上限"));
        var result = await _service.UpdateAsync(projectId, chapterId, request, cancellationToken);
        if (result is null) return NotFound(ApiResponse<ChapterResponse>.Fail("Chapter not found"));
        result.RolePrototypeConfigurable=await CanConfigureRolePrototype(projectId,chapterId,cancellationToken);
        result.FirstCaseNativeDraft=await IsNativeFirstCase(projectId,chapterId,cancellationToken);
        await ReadRoleControlsAsync(result,cancellationToken);
        return Ok(ApiResponse<ChapterResponse>.Ok(result));
    }

    /// <summary>触发本章节自动规划（写回 Conflict/EmotionCurve/KeyCharacterIds/MustIncludePoints）。</summary>
    [HttpPost("{chapterId:guid}/auto-plan")]
    public async Task<ActionResult<ApiResponse<string>>> AutoPlan(Guid projectId, Guid chapterId, CancellationToken ct)
    {
        if (await IsRolePrototypeChapter(projectId,chapterId,ct)||await NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,projectId,ct)) return Conflict(ApiResponse<string>.Fail("当前受保护版本禁用自动规划。"));
        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<ChapterAutoPlanJob>(
            job => job.ExecuteAsync(projectId, chapterId, userId));
        return Ok(ApiResponse<string>.Ok("已提交章节自动规划任务"));
    }

    /// <summary>触发本章节草稿生成（基于章节计划字段）。</summary>
    [HttpPost("{chapterId:guid}/generate-draft")]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<ChapterDraftTaskResponse>>> GenerateDraft(
        Guid projectId,
        Guid chapterId,
        [FromBody] GenerateChapterDraftRequest? request,
        CancellationToken ct)
    {
        if (await NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,projectId,ct))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("请使用首案本机专用入口；不得改走旧生成。"));

        if (request?.RequestId == Guid.Empty)
            return BadRequest(ApiResponse<ChapterDraftTaskResponse>.Fail("请求编号不能为空。"));
        if (await _draftTasks.HasProtectedSubmissionConflictAsync(projectId, chapterId, request?.RequestId, ct))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("本章已有不兼容的生成任务或请求编号。"));

        var chapter = await _draftTasks.ReadChapterAsync(projectId, chapterId, ct);
        if (chapter is null)
            return NotFound(ApiResponse<ChapterDraftTaskResponse>.Fail("章节不存在"));
        var identity=ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson);
        var roleLifecycle=identity?.Version==2&&RoleScope(projectId,chapter.StoryOutlineId)&&
            LocalIdentityPolicyPin.RoleLifecycleExecution(projectId,chapter.StoryOutlineId,chapterId,chapter.Number);
        if(identity?.Version!=2&&await RoleProjectAsync(projectId,ct))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("角色线不允许走旧生成。"));
        if(roleLifecycle&&CurrentUserId is Guid roleOwner&&
           !await StagedDerivedPublication.ValidateRolePriorChainAsync(PublicationDb,roleOwner,projectId,chapter.StoryOutlineId,chapterId,chapter.Number,identity!,ct))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("角色身份或前章选择未获核实。"));
        if (identity is { Version:2 } &&
            (!LocalIdentityPolicyPin.RolePrototypeEnabled || chapter.Status!=ChapterStatus.Planned || (!roleLifecycle&&(chapter.Number!=1||LocalIdentityPolicyPin.RoleLifecycleRequested)) ||
             chapter.DraftText is not null || chapter.FinalText is not null || chapter.DraftSummary is not null ||
             chapter.LastDraftTaskId is not null ||
             !await PublicationDb.StoryOutlines.AnyAsync(o=>o.Id==chapter.StoryOutlineId&&o.StoryProjectId==projectId&&o.Mode==GenerationMode.Original&&o.SourceNovelId==null&&o.PreviousOutlineId==null,ct) ||
             (!roleLifecycle&&await PublicationDb.Chapters.AnyAsync(other=>other.StoryProjectId==projectId&&other.Id!=chapter.Id,ct)) ||
             await IsNativeFirstCase(projectId, chapterId, ct)))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("角色ID原型仅允许当前本机确认过的唯一空白首章。"));
        if (!LocalIdentityPolicyPin.Matches(chapter))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("身份清单尚未重新确认或范围指纹不一致，未创建任务。"));
        if (string.IsNullOrWhiteSpace(chapter.Goal) || chapter.Number <= 0)
            return UnprocessableEntity(ApiResponse<ChapterDraftTaskResponse>.Fail(
                string.IsNullOrWhiteSpace(chapter.Goal) ? "请先填写并保存本章目标。" : "请先设置有效的章节编号。"));

        if (request?.HasReservedContinuitySourcePolicy == true)
            return UnprocessableEntity(ApiResponse<ChapterDraftTaskResponse>.Fail(
                "普通生成不接受承接策略字段；空白首章请明确调用受保护入口。"));

        string? provider = null;
        if (MuseSpace.Infrastructure.Llm.LocalDotPhases.Enabled)
        {
            var local = MuseSpace.Infrastructure.Llm.LocalDotPhases.ReadScope()!;
            if (!User.IsInRole("User") || !MuseSpace.Infrastructure.Llm.LocalDotPhases.Matches(local, chapter, CurrentUserId)
                || request?.RequestId is null || request.RequestId == Guid.Empty || request.Disclosures is { Count: > 0 } ||
                request.IncludeNovelContext || request.ReferenceText is not null || request.ReferenceFocus is not null ||
                request.ReferenceStrength is not null || request.SourceNovelId is not null || request.GenerationMode is not null ||
                request.OriginalRangeStart is not null || request.OriginalRangeEnd is not null ||
                request.ContinuationStartChapterNumber is not null || request.RelatedCharacterIds is not null ||
                request.BranchTopic is not null || request.DivergencePolicy is not null)
                return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("不在当前本机写作范围。"));
            provider = MuseSpace.Infrastructure.Llm.LocalDotPhases.Provider;
            if (await _draftTasks.FindLocalOriginalAsync(projectId, chapterId, ct) is { } original
                && original.RequestId != request.RequestId)
                return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("请核对原任务，不允许重新提交。"));
        }
        var fingerprint = provider is not null || request?.RequestId is null
            ? null : ChapterDraftTracker.SubmissionFingerprint(request);
        if (fingerprint is not null && request?.RequestId is Guid key &&
            await _draftTasks.FindRequestAsync(projectId, chapterId, key, CurrentUserId, ct) is { } earlier)
        {
            if (!await _draftTasks.MatchesSubmissionAsync(earlier.Id, fingerprint, ct))
                return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("请求编号与原参数不符，请查询原请求。"));
            return Accepted(ApiResponse<ChapterDraftTaskResponse>.Ok(await _draftTasks.DescribeReceiptAsync(earlier, ct)));
        }
        // 定稿章可重新生成草稿：新草稿与现定稿并存对比，采纳才替换，旧定稿归档可读回。
        // 受保护/角色原型通道已在上方各自拦截，不受此放行影响。
        var (task, created) = await _draftTasks.CreateAsync(chapter, CurrentUserId, request?.RequestId, ct,
            initialProvider: provider, submissionSha256: fingerprint);
        if (provider is not null && task.Provider != provider)
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("原任务不属于当前本机写作范围。"));
        // Persisted task type is authoritative even if the protected approval is revoked.
        if (task.TaskType != BackgroundTaskType.ChapterDraftGeneration)
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("本章已有不兼容的生成任务或请求编号。"));
        if (!created && (task.RequestId is null || task.RequestId != request?.RequestId || task.UserId != CurrentUserId ||
            (provider is null && (fingerprint is null || !await _draftTasks.MatchesSubmissionAsync(task.Id, fingerprint, ct)))))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("本章已有未决任务，或请求编号与原参数不符。请查询原请求。"));
        if (created)
        {
            string? jobId = null;
            try
            {
                jobId = fingerprint is null
                    ? _backgroundJobs.Enqueue<ChapterDraftJob>(
                        job => job.ExecuteTrackedAsync(task.Id, projectId, chapterId, request, CancellationToken.None))
                    : _backgroundJobs.Enqueue<ChapterDraftJob>(
                        job => job.ExecuteReceiptTrackedAsync(task.Id, projectId, chapterId, request!, CancellationToken.None));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Enqueue failed for chapter draft task {TaskId}", task.Id);
                await _draftTasks.FinishAsync(task, BackgroundTaskStatus.Pending,
                    "ENQUEUE_FAILED", "排队回执未确认。请查询原请求。", CancellationToken.None);
            }
            if (jobId is not null)
            {
                try
                {
                    await _draftTasks.SetJobIdAsync(task.Id, jobId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not link Hangfire job {JobId} to draft task {TaskId}", jobId, task.Id);
                }
            }
            task = await _draftTasks.FindAsync(projectId, chapterId, task.Id, ct) ?? task;
        }

        return Accepted(ApiResponse<ChapterDraftTaskResponse>.Ok(await _draftTasks.DescribeReceiptAsync(task, ct)));
    }

    [HttpPost("{chapterId:guid}/draft-recovery-attempts")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterDraftTaskResponse>>> BeginRecoveryAttempt(
        Guid projectId, Guid chapterId, [FromBody] ChapterDraftRecoveryRequest request, CancellationToken ct)
    {
        if(await IsRolePrototypeChapter(projectId,chapterId,ct))return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("角色ID原型不支持新尝试或重发，只读取原任务。"));
        if (await IsNativeFirstCase(projectId, chapterId, ct))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("请使用首案本机专用入口；不得改走旧生成。"));

        if (!PrivatePublicationHost || !User.IsInRole("User") || CurrentUserId is not Guid owner ||
            LocalDotPhases.ReadScope() is not { } scope || scope.Owner != owner || scope.Project != projectId ||
            scope.Chapter != chapterId || LocalDotPhases.ReadRecovery(scope) is not { } approval)
            return StatusCode(405, ApiResponse<ChapterDraftTaskResponse>.Fail("没有匹配的本章新尝试窗口。"));
        const string pending = "新尝试未确认；请使用同一请求编号查看，不要再次提交。";
        try
        {
            var result = await ChapterDraftRecovery.ReserveAsync(PublicationDb, scope, approval, owner, request, ct);
            if (result is not { } admitted) return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail(pending));
            if (admitted.Created)
            {
                // Enqueue is possible exactly once, in the creator's call. Unclear enqueue never
                // authorizes an enqueue retry, even when the same HTTP request is replayed.
                var id = _backgroundJobs.Enqueue<ChapterDraftJob>(job => job.ExecuteTrackedAsync(
                    admitted.Task.Id, projectId, chapterId, null, CancellationToken.None));
                if (string.IsNullOrWhiteSpace(id)) return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail(pending));
                await _draftTasks.SetJobIdAsync(admitted.Task.Id, id, CancellationToken.None);
            }
            return Accepted(ApiResponse<ChapterDraftTaskResponse>.Ok(ChapterDraftTracker.ToResponse(admitted.Task)
                with { RecoveryAttemptId = admitted.Intent.AttemptId }));
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException or IOException or
            UnauthorizedAccessException or LocalDotHoldException or JsonException or global::Hangfire.BackgroundJobClientException)
        {
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail(pending));
        }
    }

    [HttpGet("{chapterId:guid}/draft-recovery-attempts/{requestId:guid}")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterDraftTaskResponse>>> ReadRecoveryAttempt(Guid projectId,
        Guid chapterId, Guid requestId, CancellationToken ct)
    {
        if (!PrivatePublicationHost || !User.IsInRole("User") || CurrentUserId is not Guid owner)
            return NotFound(ApiResponse<ChapterDraftTaskResponse>.Fail("没有可核对的本章新尝试。"));
        // A cold/read-only host has no writing scope. Persisted identity, not a live write token,
        // authorizes this GET. It never calls reservation or Hangfire.
        var found = await ChapterDraftRecovery.ReadPersistedAttemptAsync(PublicationDb, owner, projectId, chapterId, requestId, ct);
        return found is { } original
            ? Ok(ApiResponse<ChapterDraftTaskResponse>.Ok(ChapterDraftTracker.ToResponse(original.Task)
                with { RecoveryAttemptId = original.Intent.AttemptId }))
            : NotFound(ApiResponse<ChapterDraftTaskResponse>.Fail("原请求未确认；不要重新提交。"));
    }

    [HttpPost("{chapterId:guid}/generate-blank-first-chapter-v1")]
    [ProjectAccess]
    public IActionResult GenerateBlankFirstChapterV1()
        => StatusCode(StatusCodes.Status410Gone,
            ApiResponse<BlankFirstChapterDraftSubmission>.Fail("旧版入口缺少固定批准资料，不接受空白首章请求。"));

    // New route and task are bound by server approval; request data cannot provide the trusted pin.
    [HttpPost("{chapterId:guid}/generate-blank-first-chapter-v2")]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<BlankFirstChapterDraftSubmission>>> GenerateBlankFirstChapterV2(
        Guid projectId, Guid chapterId, [FromBody] JsonElement request,
        [FromServices] MuseSpaceDbContext db, CancellationToken ct)
    {
        if (await RoleProjectAsync(projectId,ct)||await IsNativeFirstCase(projectId, chapterId, ct))
            return Conflict(ApiResponse<BlankFirstChapterDraftSubmission>.Fail("请使用首案本机专用入口；不得改走旧生成。"));

        const int policyVersion = 2;
        if (!TryGetProtectedDraftRequestId(request, out var requestId))
            return UnprocessableEntity(ApiResponse<BlankFirstChapterDraftSubmission>.Fail(
                "空白首章请求只接受一个不重复的 requestId（非空 UUID）。"));

        var approved = ApprovedBlankFirstChapter.ReadConfigured();
        if (approved is null || User.Identity?.IsAuthenticated != true ||
            !approved.MatchesAdmission(CurrentUserId, projectId, chapterId, requestId))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<BlankFirstChapterDraftSubmission>.Fail("空白首章没有匹配的固定批准资料，未提交。"));
        if (!await approved.TargetMatchesAsync(db, ct))
            return UnprocessableEntity(ApiResponse<BlankFirstChapterDraftSubmission>.Fail(
                "空白首章作者、章或大纲已变化，未提交。"));

        var (task, created) = await _draftTasks.CreateAsync(approved.TaskChapter(), CurrentUserId, requestId, ct, approved.TaskId);
        if (!created)
            return Conflict(ApiResponse<BlankFirstChapterDraftSubmission>.Fail(
                "未新建空白首章任务：已有任务或请求编号已用。请核实原任务，不要自动改走普通生成或更换请求编号重提。"));

        string jobId;
        try
        {
            jobId = _backgroundJobs.Enqueue<ChapterDraftJob>(
                job => job.ExecuteApprovedBlankFirstChapterV2Async(task.Id, projectId, chapterId,
                    approved.RunId, approved.Sha256, CancellationToken.None));
            if (string.IsNullOrWhiteSpace(jobId)) throw new InvalidOperationException("Missing queue receipt.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Enqueue failed for protected draft task {TaskId}", task.Id);
            await _draftTasks.FinishAsync(task, BackgroundTaskStatus.Pending, "ENQUEUE_FAILED",
                "空白首章任务未确认入队，请核实原任务。", CancellationToken.None);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<BlankFirstChapterDraftSubmission>.Fail("空白首章任务未确认入队。"));
        }
        try
        {
            await _draftTasks.SetJobIdAsync(task.Id, jobId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not link Hangfire job {JobId} to protected draft task {TaskId}", jobId, task.Id);
        }

        task = await _draftTasks.FindAsync(projectId, chapterId, task.Id, ct) ?? task;
        return Accepted(ApiResponse<BlankFirstChapterDraftSubmission>.Ok(
            new(policyVersion, ChapterContract.BlankFirstChapter, false, ChapterDraftTracker.ToResponse(task))));
    }

    [HttpPost("{chapterId:guid}/generate-selected-continuation-v1")]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<SelectedContinuationSubmission>>> GenerateSelectedContinuationV1(
        Guid projectId, Guid chapterId, [FromBody] JsonElement request,
        [FromServices] MuseSpaceDbContext db, CancellationToken ct)
    {
        if (await RoleProjectAsync(projectId,ct)||await IsNativeFirstCase(projectId, chapterId, ct))
            return Conflict(ApiResponse<SelectedContinuationSubmission>.Fail("请使用首案本机专用入口；不得改走旧生成。"));

        if (!TryGetProtectedDraftRequestId(request, out var requestId))
            return UnprocessableEntity(ApiResponse<SelectedContinuationSubmission>.Fail(
                "所选前稿承接只接受一个不重复的 requestId（非空 UUID）。"));

        var approved = ApprovedSelectedChapterTwo.ReadConfigured();
        if (approved is null || User.Identity?.IsAuthenticated != true ||
            !approved.MatchesAdmission(CurrentUserId, projectId, chapterId, requestId))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<SelectedContinuationSubmission>.Fail("第二章没有匹配的固定选择授权，未提交。"));
        if (await approved.VerifySelectionAsync(_draftTasks, db, ct) is null)
            return UnprocessableEntity(ApiResponse<SelectedContinuationSubmission>.Fail(
                "所选前稿缺失、过期、任务或版本不匹配，未提交。"));

        var (task, created) = await _draftTasks.CreateAsync(approved.TaskChapter(), CurrentUserId, requestId, ct,
            approved.TaskId, BackgroundTaskType.ApprovedSelectedChapterDraft);
        if (!created)
            return Conflict(ApiResponse<SelectedContinuationSubmission>.Fail(
                "已有任务或请求编号已用。请核实原任务，不要改走普通续写。"));
        string jobId;
        try
        {
            jobId = _backgroundJobs.Enqueue<ChapterDraftJob>(
                job => job.ExecuteApprovedSelectedChapterTwoV1Async(task.Id, projectId, chapterId,
                    approved.RunId, approved.Sha256, CancellationToken.None));
            if (string.IsNullOrWhiteSpace(jobId)) throw new InvalidOperationException("Missing queue receipt.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Enqueue failed for selected continuation task {TaskId}", task.Id);
            await _draftTasks.FinishAsync(task, BackgroundTaskStatus.Pending, "ENQUEUE_FAILED",
                "第二章任务未确认入队。", CancellationToken.None);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<SelectedContinuationSubmission>.Fail("第二章任务未确认入队。"));
        }
        try
        {
            await _draftTasks.SetJobIdAsync(task.Id, jobId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not link selected continuation job {JobId} to task {TaskId}", jobId, task.Id);
        }
        task = await _draftTasks.FindAsync(projectId, chapterId, task.Id, ct) ?? task;
        return Accepted(ApiResponse<SelectedContinuationSubmission>.Ok(
            new(1, ChapterContract.ApprovedCh2Predecessor, false, ChapterDraftTracker.ToResponse(task))));
    }

    private static bool TryGetProtectedDraftRequestId(JsonElement request, out Guid requestId)
    {
        requestId = Guid.Empty;
        if (request.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in request.EnumerateObject())
        {
            // JSON element enumeration retains duplicate fields. Require exact wire schema.
            if (requestId != Guid.Empty || !field.NameEquals("requestId") ||
                field.Value.ValueKind != JsonValueKind.String || !field.Value.TryGetGuid(out requestId) ||
                requestId == Guid.Empty)
                return false;
        }
        return requestId != Guid.Empty;
    }

    [HttpGet("{chapterId:guid}/generate-draft")]
    [ProjectAccess]
    [SkipLlmPreference]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ApiResponse<ChapterDraftTaskResponse?>>> GetDraftGeneration(
        Guid projectId, Guid chapterId, [FromQuery] Guid? taskId, CancellationToken ct, [FromQuery] Guid? requestId = null)
    {
        if (requestId == Guid.Empty || requestId.HasValue && taskId.HasValue)
            return BadRequest(ApiResponse<ChapterDraftTaskResponse?>.Fail("请提供一个有效的原任务或原请求编号。"));
        if (requestId.HasValue && await NativeFirstCaseScope.IsProjectAsync(HttpContext, CurrentUserId, projectId, ct))
            return NotFound(ApiResponse<ChapterDraftTaskResponse?>.Fail("请从首案专用入口查询原请求。"));
        var task = requestId is Guid exact
            ? await _draftTasks.FindRequestAsync(projectId, chapterId, exact, CurrentUserId, ct)
            : await _draftTasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is null && (taskId.HasValue || requestId.HasValue))
            return NotFound(ApiResponse<ChapterDraftTaskResponse?>.Fail("生成任务不存在"));

        return Ok(ApiResponse<ChapterDraftTaskResponse?>.Ok(
            task is null ? null : await _draftTasks.DescribeReceiptAsync(task, ct)));
    }

    /// <summary>作者放弃已失败的普通生成任务并解锁本章（游客项目同样可用，
    /// 只需项目访问权）。先核对原任务回执再放弃；任务记录与追踪保留。
    /// 受保护通道任务不可放弃。</summary>
    [HttpPost("{chapterId:guid}/generate-draft/tasks/{taskId:guid}/abandon")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterDraftTaskResponse>>> AbandonDraftTask(
        Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct)
    {
        var task = await _draftTasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is null)
            return NotFound(ApiResponse<ChapterDraftTaskResponse>.Fail("生成任务不存在"));
        if (!await _draftTasks.AbandonFailedTaskAsync(projectId, chapterId, taskId, ct))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail(
                "只有已失败的普通生成任务可以放弃；运行中或受保护通道任务请先核对原任务。"));
        var refreshed = await _draftTasks.FindAsync(projectId, chapterId, taskId, ct) ?? task;
        return Ok(ApiResponse<ChapterDraftTaskResponse>.Ok(await _draftTasks.DescribeReceiptAsync(refreshed, ct)));
    }

    /// <summary>旧定稿版本历史（采纳新草稿替换定稿时归档）。</summary>
    [HttpGet("{chapterId:guid}/final-versions")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<List<ChapterFinalVersionResponse>>>> ListFinalVersions(
        Guid projectId, Guid chapterId, CancellationToken ct)
    {
        var versions = await _service.ListFinalVersionsAsync(projectId, chapterId, ct);
        return Ok(ApiResponse<List<ChapterFinalVersionResponse>>.Ok(versions));
    }

    [HttpGet("{chapterId:guid}/generate-draft/checks")]
    [ProjectAccess]
    [SkipLlmPreference]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ApiResponse<List<AgentSuggestionResponse>>>> GetDraftChecks(
        Guid projectId, Guid chapterId, CancellationToken ct)
        => Ok(ApiResponse<List<AgentSuggestionResponse>>.Ok(await _draftTasks.ReadChecksAsync(projectId, chapterId, ct)));

    [HttpGet("{chapterId:guid}/generate-draft/runs")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterDraftRunPage>>> ListDraftRuns(
        Guid projectId, Guid chapterId, [FromQuery] int? offset, CancellationToken ct, [FromQuery] MuseSpace.Domain.Enums.BackgroundTaskStatus? status = null)
    {
        var runs = await _draftTasks.ListRunsAsync(projectId, chapterId, offset ?? 0, ct, status);
        return Ok(ApiResponse<ChapterDraftRunPage>.Ok(runs));
    }

    [HttpGet("{chapterId:guid}/generate-draft/runs/{taskId:guid}")]
    [ProjectAccess]
    [SkipLlmPreference]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ApiResponse<ChapterDraftTraceDetails>>> GetDraftTrace(
        Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct)
    {
        // Trial trace is private even if a project's current sharing scope has changed.
        var actor = ProjectRequesterIdentity.TryRead(User, out var authenticated) ? authenticated : null;
        var details = await _draftTasks.ReadTraceAsync(projectId, chapterId, taskId, ct, actor);
        return details is null
            ? NotFound(ApiResponse<ChapterDraftTraceDetails>.Fail("生成任务不存在"))
            : Ok(ApiResponse<ChapterDraftTraceDetails>.Ok(details));
    }

    /// <summary>触发本章节草稿修改（基于用户指令对已有草稿进行重写）。</summary>
    [HttpPost("{chapterId:guid}/revise-draft")]
    public async Task<ActionResult<ApiResponse<string>>> ReviseDraft(
        Guid projectId,
        Guid chapterId,
        [FromBody] ReviseDraftRequest request, CancellationToken cancellationToken)
    {
        if (await IsRolePrototypeChapter(projectId,chapterId,cancellationToken)||PrivatePublicationHost || await NativeFirstCaseScope.IsProjectAsync(HttpContext,CurrentUserId,projectId,cancellationToken) || await IsStagedChapter(projectId, chapterId, cancellationToken))
            return Conflict(ApiResponse<string>.Fail("当前受控版本不允许旧修订流程覆盖"));
        if (string.IsNullOrWhiteSpace(request.Instruction))
            return BadRequest(ApiResponse<string>.Fail("修改说明不能为空"));
        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<ChapterDraftRevisionJob>(
            job => job.ExecuteAsync(projectId, chapterId, userId, request));
        return Ok(ApiResponse<string>.Ok("已提交草稿修改任务"));
    }

    /// <summary>
    /// 一键将草稿采用为定稿：FinalText = DraftText，Status 升至 Finalized；保留 DraftText 用于对照。
    /// 若定稿已有内容且未指定 OverrideExisting=true，返回 409，前端应二次确认后重试。
    /// </summary>
    [HttpPost("{chapterId:guid}/adopt-draft")]
    public async Task<ActionResult<ApiResponse<AdoptDraftResponse>>> AdoptDraft(
        Guid projectId,
        Guid chapterId,
        [FromBody] AdoptDraftRequest? request,
        CancellationToken cancellationToken)
    {
        if(await IsRolePrototypeChapter(projectId,chapterId,cancellationToken))
        {
            var roleChapter=await _draftTasks.ReadChapterAsync(projectId,chapterId,cancellationToken);
            if(roleChapter is null||!PrivatePublicationHost||
                (!RoleScope(projectId,roleChapter.StoryOutlineId)&&!(CurrentUserId is Guid nativeOwner&&
                    await IsNativeFirstCase(projectId,chapterId,cancellationToken)&&NativeFirstCaseApproval.IsRoleAdmission(nativeOwner,projectId,roleChapter.StoryOutlineId,chapterId,roleChapter.Number)))||
                !HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("DotCloud:AdoptionOnly"))
                return Conflict(ApiResponse<AdoptDraftResponse>.Fail("角色ID原型仅供隔离验证；必须使用当前明确角色采用范围。"));
        }
        if (PrivatePublicationHost || await IsStagedChapter(projectId, chapterId, cancellationToken))
        {
            // A tracked candidate can never fall through to legacy FinalText assignment.
            var config = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            var role = config["DotCloud:AdoptionDatabaseRole"];
            if (!PrivatePublicationHost || !config.GetValue<bool>("DotCloud:AdoptionOnly") ||
                role is null || !User.IsInRole("User") || CurrentUserId is not Guid owner || request is null ||
                !Guid.TryParse(config["DotCloud:AdoptionOwner"], out var allowedOwner) || allowedOwner != owner ||
                !Guid.TryParse(config["DotCloud:AdoptionTask"], out var allowedTask) || allowedTask == Guid.Empty ||
                allowedTask != request.ExpectedTaskId ||
                !Guid.TryParse(config["DotCloud:AdoptionOutline"], out var allowedOutline) || allowedOutline == Guid.Empty ||
                !uint.TryParse(config["DotCloud:AdoptionReadyVersion"], out var allowedVersion) || allowedVersion == 0 ||
                allowedVersion != request.ExpectedChapterVersion ||
                config["DotCloud:AdoptionDraftSha256"] is not { Length: 64 } allowedHash ||
                !string.Equals(allowedHash, request.ExpectedDraftHash, StringComparison.OrdinalIgnoreCase))
                return Conflict(ApiResponse<AdoptDraftResponse>.Fail("当前版本尚未采用；需要独立采用服务核对原任务"));
            try
            {
                var target = await _draftTasks.ReadChapterAsync(projectId, chapterId, cancellationToken);
                if (target?.StoryOutlineId != allowedOutline)
                    return Conflict(ApiResponse<AdoptDraftResponse>.Fail("大纲不在当前采用范围。"));
                var published = await StagedDerivedPublication.AdoptAsync(PublicationDb, owner, projectId, chapterId,
                    request, role, cancellationToken);
                if (published is null)
                    return Conflict(ApiResponse<AdoptDraftResponse>.Fail("当前版本或发布前提无法确认；请仅查看原任务与章节"));
                return Ok(ApiResponse<AdoptDraftResponse>.Ok(published));
            }
            catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException or JsonException)
            {
                _logger.LogWarning("Tracked draft publication not confirmed for {ChapterId}; read original only", chapterId);
                return Conflict(ApiResponse<AdoptDraftResponse>.Fail("采用结果未确认；请仅查看原任务与章节"));
            }
        }

        var (response, failureReason) = await _service.AdoptDraftAsync(
            projectId, chapterId, request?.OverrideExisting ?? false, cancellationToken);

        if (response is null && failureReason is null)
        {
            return NotFound(ApiResponse<AdoptDraftResponse>.Fail("Chapter not found"));
        }

        if (failureReason == AdoptDraftFailureReasons.DraftEmpty)
        {
            return BadRequest(ApiResponse<AdoptDraftResponse>.Fail("草稿为空，无法采用"));
        }

        if (failureReason == AdoptDraftFailureReasons.ExistingFinalConflict)
        {
            // 409 + 携带数据，前端可读取 PreviousFinalLength / DraftLength 弹二次确认
            return Conflict(new ApiResponse<AdoptDraftResponse>
            {
                Success = false,
                Data = response,
                ErrorMessage = "定稿已有内容，请确认是否覆盖",
            });
        }

        return Ok(ApiResponse<AdoptDraftResponse>.Ok(response!));
    }

    /// <summary>为单个章节补充缺失的 Conflict / EmotionCurve / MustIncludePoints 计划字段。</summary>
    [HttpPost("{chapterId:guid}/enrich-plan")]
    public async Task<ActionResult<ApiResponse<string>>> EnrichPlan(Guid projectId, Guid chapterId,CancellationToken ct)
    {
        if(await IsRolePrototypeChapter(projectId,chapterId,ct)) return Conflict(ApiResponse<string>.Fail("角色ID原型不允许自动补写计划。"));
        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<ChapterPlanEnrichJob>(
            job => job.ExecuteByChapterAsync(projectId, chapterId, userId));
        return Ok(ApiResponse<string>.Ok("已提交章节计划补充任务"));
    }
}
