using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Contracts.Common;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Api.Controllers;

public sealed partial class ProtectedAuthorManuscriptController
{
    private const string MixedPath = "~/api/projects/{projectId:guid}/chapters/{chapterId:guid}/prepared-continuation-materials-v1/mixed-preview";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record MixedApproval(Guid ProjectId, Guid ChapterId, uint ChapterVersion, Guid PreviousChapterId,
        Guid VersionId, Guid ReviewId, string TitleSha256, string GoalSha256, string PlanSha256,
        string[] StyleRules, DateTimeOffset ExpiresUtc);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CaptureRequest(Guid SelectionId, uint ChapterVersion, string OfferSha256);

    public sealed record NativePredecessor(Guid ChapterId, Guid SelectionId, Guid TaskId, Guid RequestId,
        uint ChapterVersion, string ContentSha256)
    {
        public string Source => "native";
    }

    public sealed record CollaborationPredecessor(AdoptedCollaborationPin Pin)
    {
        public string Source => "author-collaboration";
    }

    public sealed record MixedPreview(Guid ChapterId, uint ChapterVersion, NativePredecessor Native,
        CollaborationPredecessor Collaboration, PromptCompileStep.PreparedWriterEvidence WriterPreflight, bool Captured)
    {
        public bool DispatchAuthorized => false;
    }

    public sealed record CapturedInput(Guid SelectionId, string OfferSha256, string SystemPrompt, string UserPrompt);
    private sealed record CompiledMixed(MixedPreview Preview, PromptCompileStep.PreparedWriterInput Input);

    [HttpGet(MixedPath), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<MixedPreview>>> MixedPreflight(Guid projectId, Guid chapterId, CancellationToken ct) =>
        RunMixed<MixedPreview>(projectId, chapterId,
            (writer, built) => Ok(ApiResponse<MixedPreview>.Ok(built.Preview with
            {
                Captured = writer.Read(chapterId) is { } capture &&
                    capture.SelectionId == built.Preview.Collaboration.Pin.SelectionId &&
                    capture.OfferSha256 == built.Preview.WriterPreflight.OfferPayloadSha256,
            })), ct);

    [HttpPost(MixedPath + "/capture"), RequestSizeLimit(4096), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<MixedPreview>>> CaptureMixedInput(
        Guid projectId, Guid chapterId, CaptureRequest request, CancellationToken ct) =>
        RunMixed<MixedPreview>(projectId, chapterId, (writer, built) =>
        {
            var preview = built.Preview;
            if (request.SelectionId != preview.Collaboration.Pin.SelectionId ||
                request.ChapterVersion != preview.ChapterVersion ||
                request.OfferSha256 != preview.WriterPreflight.OfferPayloadSha256 ||
                !writer.TryCapture(chapterId, new(request.SelectionId, request.OfferSha256,
                    built.Input.SystemPrompt, built.Input.UserPrompt)))
                return Conflict(ApiResponse<MixedPreview>.Fail("第三章输入或选稿已变化，或已完成一次合成捕获。"));
            return Ok(ApiResponse<MixedPreview>.Ok(preview with { Captured = true }));
        }, ct);

    [HttpGet(MixedPath + "/capture"), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<CapturedInput>>> ReadCapturedMixedInput(
        Guid projectId, Guid chapterId, CancellationToken ct) =>
        RunMixed<CapturedInput>(projectId, chapterId, (writer, built) =>
        {
            var input = writer.Read(chapterId);
            if (input is null || input.OfferSha256 != built.Preview.WriterPreflight.OfferPayloadSha256 ||
                input.SelectionId != built.Preview.Collaboration.Pin.SelectionId)
                return NotFound(ApiResponse<CapturedInput>.Fail("未找到当前选稿的合成写手输入。"));
            return Ok(ApiResponse<CapturedInput>.Ok(new(input.SelectionId, input.OfferSha256, input.SystemPrompt, input.UserPrompt)));
        }, ct);

    private async Task<ActionResult<ApiResponse<T>>> RunMixed<T>(Guid project, Guid chapter,
        Func<SyntheticContinuationWriter, CompiledMixed, ActionResult<ApiResponse<T>>> action, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ProtectedAuthorFixture.IsEnabled(configuration, host.EnvironmentName) ||
            configuration["ProtectedAuthorManuscript:SyntheticMixedApproval"] is not { Length: > 0 and <= 12_000 } raw)
            return NotFound(ApiResponse<T>.Fail("混合来源承接未开放。"));

        MixedApproval? approval;
        try { approval = JsonSerializer.Deserialize<MixedApproval>(raw, JsonSerializerOptions.Web); }
        catch (JsonException) { return Conflict(ApiResponse<T>.Fail("第三章合成批准无法核验。")); }
        if (approval is null || approval.ProjectId != project || approval.ChapterId != chapter)
            return NotFound(ApiResponse<T>.Fail("未找到获准的第三章。"));

        return await Run<T>(project, approval.PreviousChapterId, false, async scope =>
        {
            var writer = HttpContext.RequestServices.GetRequiredService<SyntheticContinuationWriter>();
            var built = await CompileMixed(project, approval, scope);
            if (built is null || approval.ExpiresUtc <= DateTimeOffset.UtcNow)
                return Conflict(ApiResponse<T>.Fail("第三章审批、已采用前稿或写手输入待核。"));
            return action(writer, built);
        }, ct);
    }

    private async Task<CompiledMixed?> CompileMixed(Guid project, MixedApproval approval, Scope scope)
    {
        if (approval.ExpiresUtc <= DateTimeOffset.UtcNow || approval.StyleRules is not { Length: 3 } styles ||
            styles.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 1500 || s.Any(char.IsControl)))
            return null;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT 1 FROM chapters WHERE "Id"={approval.ChapterId} AND "StoryProjectId"={project} FOR SHARE
            """, scope.Ct);
        var chapters = await db.Chapters.AsNoTracking().Where(c => c.StoryProjectId == project)
            .OrderBy(c => c.Number).Take(4).ToArrayAsync(scope.Ct);
        if (chapters.Length != 3) return null;
        var native = chapters[0];
        var previous = chapters[1];
        var target = chapters[2];
        var outline = NativeFirstCaseApproval.PreparedIds(project).Outline;
        if (chapters.Where((c,i) => c.Number != i + 1 || c.StoryOutlineId != outline).Any() ||
            native.Id != scope.Grant.PreviousChapter || previous.Id != scope.Chapter ||
            previous.IdentityPolicyStale || ChapterIdentityPolicy.Read(previous.IdentityPolicyJson) is not { Version: 2 } identities ||
            target.Id != approval.ChapterId || target.Version != approval.ChapterVersion ||
            target.Status != ChapterStatus.Planned || target.LastDraftTaskId is not null || target.DraftText is not null ||
            target.FinalText is not null || target.DraftSummary is not null || target.ContractSnapshot is not null ||
            !ApprovedText(target.Title, approval.TitleSha256) || !ApprovedText(target.Goal, approval.GoalSha256) ||
            !ApprovedText(target.Summary, approval.PlanSha256) ||
            native.LastDraftTaskId is not Guid nativeTask || native.FinalText is not { Length: > 0 } nativeBody ||
            native.DraftSummary is not { Length: > 0 } nativeSummary ||
            NativeFirstCaseApproval.ReadRetainedAdmission(nativeTask) is not { } admission)
            return null;

        var selected = await ReadAdoption(scope);
        var version = await ReadVersion(scope);
        if (selected is null || version is null || selected.GrantId != scope.Grant.Id ||
            selected.VersionId != approval.VersionId || selected.ReviewId != approval.ReviewId ||
            !Matches(scope, version, selected.GrantId, selected.VersionId, selected.ContentSha256, selected.BasisSha256) ||
            NativeFirstCaseApproval.TextSha(version.Content) != selected.ContentSha256)
            return null;
        var review = await ReadReview(scope, version.Id);
        if (review is not { Decision: "passed" } || review.Id != selected.ReviewId ||
            review.ContentSha256 != selected.ContentSha256 || review.BasisSha256 != selected.BasisSha256 ||
            !await ActiveReviewer(scope, review.ReviewerId))
            return null;

        var collaboration = new AdoptedCollaborationPin(previous.Id, outline, selected.Id, version.Id, review.Id,
            previous.Version, version.Origin, version.ContentSha256, version.BasisSha256);
        var nativePin = new SelectedPredecessorPin(native.Id, outline, native.Number, nativeTask, native.Version,
            NativeFirstCaseApproval.TextSha(nativeBody), NativeFirstCaseApproval.TextSha(nativeSummary));
        var inherited = new ChapterIdentityPolicy(2, identities.Characters.Select(c => c with { Required = false }).ToArray(), [], [])
            { RoleActions = [] };
        var contract = new ChapterContract
        {
            ProjectId = project, OutlineId = outline, ChapterId = target.Id, ChapterNumber = target.Number,
            ChapterTitle = target.Title, SceneGoal = target.Goal, PlanSummary = target.Summary,
            IdentityPolicy = inherited, ApprovedStyleRules = styles, GenerationMode = GenerationMode.Original,
            MustIncludePoints = inherited.RequiredActions.Concat(inherited.RequiredIdentityChecks())
                .Concat(inherited.RequiredRoleActionChecks()).ToArray(),
            ContinuitySourcePolicy = NativeFirstCaseApproval.Policy, SelectedPredecessors = [nativePin],
            CollaborationPredecessor = collaboration,
            ContinuationSource = new(previous.Id, outline, previous.Number, previous.Title, true, collaboration.ContentSha256),
        };
        var services = HttpContext.RequestServices;
        var input = await PromptCompileStep.CompileMixedContinuationInputAsync(contract, version.Content,
            services.GetRequiredService<IPromptTemplateProvider>(), services.GetRequiredService<IPromptTemplateRenderer>(),
            services.GetRequiredService<ITokenCounter>(), scope.Ct);
        if (!input.Evidence.FitsBudget)
            return null;
        return new(new(target.Id, target.Version,
            new(native.Id, scope.Grant.Selection, nativeTask, admission.RequestId, native.Version, nativePin.FinalSha256),
            new(collaboration), input.Evidence, false), input);
    }

    private static bool ApprovedText(string? text, string sha) =>
        !string.IsNullOrWhiteSpace(text) && NativeFirstCaseApproval.TextSha(text) == sha;
}
