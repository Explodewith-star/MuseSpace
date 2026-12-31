using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-5 (Order=40): 将 Contract 中的场景信息写入变量 → 加载 Prompt 模板 → 渲染最终 Prompt。
/// </summary>
public sealed class PromptCompileStep : IDraftPipelineStep
{
    public string Name => "PromptCompile";
    public int Order => 40;

    private readonly IPromptTemplateProvider _templateProvider;
    private readonly IPromptTemplateRenderer _renderer;
    private readonly IStyleProfileRepository _styleProfileRepo;
    private readonly ITokenCounter _tokenCounter;
    private readonly ILogger<PromptCompileStep> _logger;

    public PromptCompileStep(
        IPromptTemplateProvider templateProvider,
        IPromptTemplateRenderer renderer,
        IStyleProfileRepository styleProfileRepo,
        ITokenCounter tokenCounter,
        ILogger<PromptCompileStep> logger)
    {
        _templateProvider = templateProvider;
        _renderer = renderer;
        _styleProfileRepo = styleProfileRepo;
        _tokenCounter = tokenCounter;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var vars = context.PromptVariables;
        if(contract.ApprovedStyleRules is not null)
            return await ExecuteSourceBoundAsync(context,ct);
        if (contract.ContinuitySourcePolicy == ChapterContract.BlankFirstChapter)
        {
            // Fail closed if another step ever seeds continuity evidence despite the boundary.
            string[] disallowed = ["previous_chapter_tail", "recent_summaries", "novel_context"];
            if (contract.ContinuationSource is not null ||
                disallowed.Any(key => HasValue(vars, key) || HasValue(context.OriginalEvidence, key)))
            {
                const string reason = "检测到空白首章不允许的旧承接来源，未生成写手输入。";
                context.Trace?.MaterialNotes.Add(reason);
                context.ShouldAbort = true;
                context.FailureCode = "CONTINUITY_SOURCE_POLICY_VIOLATION";
                context.AbortReason = reason;
                context.State = DraftState.Failed;
                return false;
            }
        }

        PopulateContractVariables(contract,vars);

        // ── 文风 ──
        var styleProfile = (context.UsesApprovedWriterInputs || contract.ContinuitySourcePolicy == NativeFirstCaseApproval.Policy || contract.IdentityPolicy?.Version==2) ? null
            : await _styleProfileRepo.GetByProjectAsync(contract.ProjectId, ct);
        if (styleProfile is not null)
            vars.TryAdd("style_requirement", FormatStyleRequirement(styleProfile));

        // ── 确保所有变量键都有默认值（防止模板中 {{var}} 未替换） ──
        EnsureDefaults(vars);
        BuildViews(context, vars);

        // ── 加载模板 + 渲染 ──
        var template = await _templateProvider.GetTemplateAsync("drafting", "scene-v1", ct);
        if (contract.ContinuitySourcePolicy == NativeFirstCaseApproval.Policy || (contract.IdentityPolicy is {Version:2} && LocalIdentityPolicyPin.RoleLifecycleExecution(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber)))
        {
            (context.RenderedSystemPrompt,context.RenderedUserPrompt)=RenderNativeLiteral(contract,vars,template,_renderer);
        }
        else if (contract.ContinuitySourcePolicy == ChapterContract.ApprovedCh2Predecessor)
        {
            // Insert the already verified text as a literal after template replacement, not as
            // a value on which later replacements could rewrite literal {{...}} in the draft.
            var marker = "APPROVED_PREDECESSOR_" + Guid.NewGuid().ToString("N");
            var literal = new Dictionary<string, string>(vars, StringComparer.OrdinalIgnoreCase)
                { ["previous_chapter_tail"] = marker };
            var system = _renderer.RenderSystemPrompt(template, literal);
            var user = _renderer.RenderUserPrompt(template, literal);
            var index = user.IndexOf(marker, StringComparison.Ordinal);
            if (context.ApprovedCh2PredecessorText is not { Length: > 0 } source ||
                source.Contains(marker, StringComparison.Ordinal) || index < 0 ||
                user.LastIndexOf(marker, StringComparison.Ordinal) != index ||
                system.Contains(marker, StringComparison.Ordinal))
            {
                context.ShouldAbort = true;
                context.State = DraftState.Failed;
                context.FailureCode = "SELECTED_PREDECESSOR_TEMPLATE_MISMATCH";
                return false;
            }
            context.RenderedSystemPrompt = system;
            context.RenderedUserPrompt = user[..index] + source + user[(index + marker.Length)..];
        }
        else
        {
            context.RenderedSystemPrompt = _renderer.RenderSystemPrompt(template, vars);
            context.RenderedUserPrompt = _renderer.RenderUserPrompt(template, vars);
        }
        if(contract.ApprovedStyleRules is { } sourceStyles)
        {
            if(contract.ContinuitySourcePolicy!=NativeFirstCaseApproval.Policy)throw new LocalDotHoldException();
            context.RenderedUserPrompt+=PreparedRoleSourceGrant.FormatStyles(sourceStyles);
        }
        // Owner-confirmed recovery direction is literal and writer-only, not prior evidence.
        if (context.RecoveryWriterInstruction is { Length: > 0 } direction)
            context.RenderedUserPrompt += "\n\n**本章新尝试：作者明确更正（仅用于本章写作，不证明既往事实）**\n" + direction;
        if (contract.IdentityPolicy is { } identities) context.RenderedUserPrompt += IdentitySuffix(identities);
        if(contract.IdentityPolicy is {Version:2} roles)
        {
            if(!LocalIdentityPolicyPin.RoleWriterAllowed(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber,contract.ContinuitySourcePolicy))
            {
                context.ShouldAbort=true;context.FailureCode="ROLE_PROTOCOL_SCOPE_HOLD";context.State=DraftState.Failed;return false;
            }
            // This is an explicit, versioned override of the generic scene-v1 output schema, not a second writer call.
            var instructions = RoleInstructions;
            if(LocalIdentityPolicyPin.RoleLifecycleExecution(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber))
            {
                if(context.Trace is not { } evidenceTrace)
                {
                    context.ShouldAbort=true;context.FailureCode="ROLE_PROTOCOL_SUMMARY_HOLD";context.State=DraftState.Failed;return false;
                }
                evidenceTrace.RequiredSummaryEvidenceProtocol=ChapterSummaryEvidence.Protocol;
                instructions += "\n\n" + ChapterSummaryEvidence.WriterInstruction;
            }
            context.RenderedSystemPrompt += "\n\n"+instructions;
            context.RenderedUserPrompt += "\n\n"+instructions;
        }
        context.WriterInputTokens = _tokenCounter.CountTokens(context.RenderedSystemPrompt)
            + _tokenCounter.CountTokens(context.RenderedUserPrompt);
        if (context.Trace is { } trace)
        {
            string[] templateSections = [template.System, template.Instruction, template.Context, template.OutputFormat];
            var templateText = string.Join("\n", templateSections);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(templateText)));
            var fields = vars.Select(variable => new ChapterDraftPromptField(
                variable.Key, !string.IsNullOrWhiteSpace(variable.Value),
                templateText.Contains($"{{{{{variable.Key}}}}}", StringComparison.Ordinal))).ToList();
            trace.WriterInput = new(template.Name, template.Version, hash, context.RenderedSystemPrompt,
                context.RenderedUserPrompt, fields, context.WriterInputTokens, context.Budget?.AvailableForPrompt);
        }
        if (context.Budget is { } budget && context.WriterInputTokens > budget.AvailableForPrompt)
        {
            context.ShouldAbort = true;
            context.FailureCode = "INPUT_TOO_LARGE";
            context.AbortReason = "本章资料超出生成预算，请缩小引用材料或拆分本章后重试。";
            context.State = DraftState.Failed;
            return false;
        }

        context.State = DraftState.Generating;

        _logger.LogDebug("Prompt 渲染完成 | vars={VarCount}, sysLen={SysLen}, userLen={UserLen}",
            vars.Count, context.RenderedSystemPrompt.Length, context.RenderedUserPrompt.Length);
        return true;
    }

    private static void PopulateContractVariables(ChapterContract contract,Dictionary<string,string> vars)
    {
        // ── 从 Contract 填充场景级变量 ──
        vars.TryAdd("scene_goal", contract.SceneGoal ?? string.Empty);
        vars.TryAdd("plan_summary", contract.PlanSummary ?? string.Empty);
        vars.TryAdd("must_include_points", string.Join("\n", contract.MustIncludePoints.Select((point, i) => $"{i + 1}. {AuthorRequirement.ForWriter(point)}")));
        vars.TryAdd("conflict", contract.Conflict ?? string.Empty);
        vars.TryAdd("emotion_curve", contract.EmotionCurve ?? string.Empty);
        vars.TryAdd("chapter_boundary", contract.BoundaryInstruction ?? string.Empty);
        vars.TryAdd("reserved_future_beats", string.Empty); // RE S0-1: 已移除

        // ── 参考文本 ──
        vars.TryAdd("reference_text", contract.ReferenceText ?? string.Empty);
        vars.TryAdd("reference_focus", BuildReferenceFocusText(contract.ReferenceFocus));
        vars.TryAdd("reference_strength", BuildReferenceStrengthText(contract.ReferenceStrength));

        // ── 创作引导上下文 ──
        if (!string.IsNullOrWhiteSpace(contract.CreativeContext))
            vars.TryAdd("creative_context", contract.CreativeContext);

    }

    private static (string System,string User) RenderNativeLiteral(ChapterContract contract,Dictionary<string,string> vars,PromptTemplate template,IPromptTemplateRenderer renderer)
    {
            var literal = new Dictionary<string,string>();
            foreach (var key in new[]{"scene_goal","plan_summary","previous_chapter_tail"})
            {
                if (!vars.TryGetValue(key,out var v) || string.IsNullOrEmpty(v)) continue;
                var mark = "MUSE_APPROVED_"+ Guid.NewGuid().ToString("N");
                literal.Add(mark,v); vars[key] = mark;
            }
            var system = renderer.RenderSystemPrompt(template,vars);
            var user = renderer.RenderUserPrompt(template,vars);
            foreach (var (marker, value) in literal)
            {
                if (!user.Contains(marker,StringComparison.Ordinal) || system.Contains(marker,StringComparison.Ordinal) || (contract.IdentityPolicy is {Version:2} && user.IndexOf(marker,StringComparison.Ordinal)!=user.LastIndexOf(marker,StringComparison.Ordinal)))
                    throw new LocalDotHoldException();
                user = user.Replace(marker,value,StringComparison.Ordinal);
            }
            vars["scene_goal"] = contract.SceneGoal ?? "";
            vars["plan_summary"] = contract.PlanSummary ?? "";
            if (contract.ContinuationSource is not null) vars["previous_chapter_tail"] = literal.Values.Last();
            return (system,user);
    }

    private static string IdentitySuffix(ChapterIdentityPolicy identities) => "\n\n【作者明确确认的本章身份及动作边界】\n" +
                ChapterIdentityPolicy.Serialize(identities) +
                "\n姓名使用精确原字或已准别名，不得使用明确禁名；required=true 必须在正文中出现原字或别名；optional无需强迫出场。可使用不歧义代词但不替代必需身份的至少一次明确识别。requiredActions是本章必须完成；deferredOrOptionalActions不是必完成项，不为凑数提前写。不得将新动作冒称前史。";
    private const string RoleInstructions = """
                【输出协议 identity-role-v1（唯一有效输出；替换上文通用 scene_text/summary/characters_appeared 格式）】
                仅输出一个 JSON 对象，精确字段 protocol、scene_segments、summary_segments、characters_appeared。
                protocol 固定为 identity-role-v1。scene_segments 与 summary_segments 为有序片段数组，每个片段只能是 {"text":"自由叙事"} 或 {"role_id":"作者确认的实体ID","variant":"canonical"}；variant 可用 canonical 或 alias:0、alias:1 等已有批准别名序号。所有实体姓名/别名只能由 role_id 片段表达，禁止在 text 中直接拼写人物姓名、别名、禁名或标记。characters_appeared 仅列正文实际 role_id（不可增减，不是姓名）。必需角色必须在正文以对应 role_id 出现，摘要不能代替。叙事自然连贯；不歧义代词可用于自由文本，角色必须本人完成已绑定的动作，不能用角色出现代替动作证明。roleActions.required=true 才必须完成，否则不强制；禁止把待后续事件提前写。正文和摘要都会由产品确定性渲染为作者批准的原字，提交前自查角色ID、动作归属和事件时序。 实际 Dot actor 先构造本次原生有序对象，再用共享 muse_actor_response 标准 JSON 序列化一次提交，换行由序列化器无损转义；不手拼 JSON，不修改已提交的正文或另行重抽。创作目标篇幅仍需努力达成，产品自行按实际规则校验，不以 actor 自设汉字数量阈值阻止合法首答投递。
                """;

    public sealed record PreparedWriterEvidence(string TemplateName,string TemplateVersion,string TemplateSha256,
        int SystemBytes,string SystemSha256,int UserBytes,string UserSha256,string OfferPayloadSha256,
        int WriterInputTokens,int AvailableForPrompt,bool FitsBudget,IReadOnlyList<ChapterDraftPromptField> Fields,
        bool PriorEmpty,bool HiddenEvidenceEmpty,string CompilerVersion,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SelectedPriorSha256=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ApprovedTitleSha256=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? SemanticJudgePriorExcluded=null);
    private sealed record PreparedRender(DraftPipelineContext Context,PreparedWriterEvidence Evidence);
    private static string Sha(string text)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static bool MatchesPreparedPredecessors(ChapterContract contract, string previous)
    {
        if (contract.ChapterNumber is < 2 or > 8 || contract.SelectedPredecessors is not { Length: > 0 } pins ||
            pins.Where((p,i) => p.Number != i + 1 || p.OutlineId != contract.OutlineId).Any() ||
            contract.ContinuationSource is not { IsFinal: true } source || source.OutlineId != contract.OutlineId ||
            source.Number != contract.ChapterNumber - 1 || string.IsNullOrWhiteSpace(previous) ||
            !string.Equals(Sha(previous), source.TextHash, StringComparison.OrdinalIgnoreCase))
            return false;
        if (contract.CollaborationPredecessor is not { } collaboration)
            return pins.Length == contract.ChapterNumber - 1 && source.ChapterId == pins[^1].ChapterId &&
                source.TextHash == pins[^1].FinalSha256;
        return contract.ChapterNumber == 3 && pins.Length == 1 && pins[0].TaskId != Guid.Empty &&
            collaboration.OutlineId == contract.OutlineId && collaboration.ChapterId == source.ChapterId &&
            collaboration.ChapterId != pins[0].ChapterId && collaboration.SelectionId != Guid.Empty &&
            collaboration.VersionId != Guid.Empty && collaboration.ReviewId != Guid.Empty &&
            collaboration.ChapterVersion > 0 && collaboration.Origin is ("author" or "agent-assisted") &&
            collaboration.BasisSha256 is { Length: 64 } basis && basis.All(char.IsAsciiHexDigitLower) &&
            collaboration.ContentSha256 == source.TextHash;
    }
    private static async Task<PreparedRender> RenderPreparedWriterAsync(ChapterContract contract,TokenBudget budget,
        IPromptTemplateProvider provider,IPromptTemplateRenderer renderer,ITokenCounter counter,CancellationToken ct,string? previous=null)
    {
        var continuation=previous is not null;
        if (continuation ? !MatchesPreparedPredecessors(contract, previous!) :
            contract.ChapterNumber != 1 || contract.SelectedPredecessors is not { Length: 0 } ||
            contract.ContinuationSource is not null || contract.CollaborationPredecessor is not null)
            throw new LocalDotHoldException();
        if(contract.ContinuitySourcePolicy!=NativeFirstCaseApproval.Policy||
           contract.GenerationMode!=GenerationMode.Original||contract.IdentityPolicy is not {Version:2} identities||
           !ChapterIdentityPolicy.Valid(identities)||contract.ApprovedStyleRules is not {Length:3} styles||
           styles.Any(string.IsNullOrWhiteSpace)||contract.SceneGoal is not {Length:>0}||contract.PlanSummary is not {Length:>0}||
           contract.Conflict is not null||contract.EmotionCurve is not null||contract.BoundaryInstruction is not null||
           contract.Disclosures is not null||contract.AllowedRevealLevel.HasValue||contract.FutureChapterSignatures.Count!=0||
           contract.ReferenceText is not null||contract.ReferenceFocus is not null||contract.ReferenceStrength is not null||
           contract.CreativeContext is not null||contract.ProjectGenre is not null||contract.SourceNovelId.HasValue||
           contract.SourceRangeStart.HasValue||contract.SourceRangeEnd.HasValue||contract.BranchTopic is not null||
           contract.ContinuationAnchor is not null||contract.RequiredCharacterIds.Count!=0||contract.AllowedLocations.Count!=0||
           contract.ForbiddenLocations.Count!=0||!contract.MustIncludePoints.SequenceEqual(identities.RequiredActions.Concat(identities.RequiredIdentityChecks()).Concat(identities.RequiredRoleActionChecks())))
            throw new LocalDotHoldException();
        var local=new DraftPipelineContext{ProjectId=contract.ProjectId,OutlineId=contract.OutlineId,ChapterId=contract.ChapterId,Contract=contract,Budget=budget};
        var vars=local.PromptVariables;
        if(continuation)vars.Add("previous_chapter_tail",previous!);
        PopulateContractVariables(contract,vars);
        EnsureDefaults(vars); BuildViews(local,vars);
        if(continuation){local.ReviewContext=null;local.RepairContext=null;} // selected prior belongs only to Writer/SelectedSourceEvidence.
        var template=await provider.GetTemplateAsync("drafting","scene-v1",ct);
        (local.RenderedSystemPrompt,local.RenderedUserPrompt)=RenderNativeLiteral(contract,vars,template,renderer);
        if(continuation){if(string.IsNullOrWhiteSpace(contract.ChapterTitle))throw new LocalDotHoldException();local.RenderedUserPrompt+="\n\n【作者明确批准的本章标题】\n"+contract.ChapterTitle;}
        local.RenderedUserPrompt+=PreparedRoleSourceGrant.FormatStyles(styles)+IdentitySuffix(identities);
        var protocol=RoleInstructions+"\n\n"+ChapterSummaryEvidence.WriterInstruction;
        local.RenderedSystemPrompt+="\n\n"+protocol;
        local.RenderedUserPrompt+="\n\n"+protocol;
        local.WriterInputTokens=counter.CountTokens(local.RenderedSystemPrompt)+counter.CountTokens(local.RenderedUserPrompt);
        var templateText=string.Join("\n",new[]{template.System,template.Instruction,template.Context,template.OutputFormat});
        var fields=vars.Select(v=>new ChapterDraftPromptField(v.Key,!string.IsNullOrWhiteSpace(v.Value),
            templateText.Contains($"{{{{{v.Key}}}}}",StringComparison.Ordinal))).ToList();
        string[] allowed=continuation?["scene_goal","plan_summary","must_include_points","chapter_boundary","previous_chapter_tail"]:["scene_goal","plan_summary","must_include_points","chapter_boundary"];
        var hiddenEmpty=vars.All(v=>allowed.Contains(v.Key,StringComparer.OrdinalIgnoreCase)||string.IsNullOrWhiteSpace(v.Value));
        var priorEmpty=string.IsNullOrWhiteSpace(vars["previous_chapter_tail"]);
        if(!hiddenEmpty||priorEmpty==continuation||continuation&&(vars["previous_chapter_tail"]!=previous||local.RenderedSystemPrompt.Contains(previous!,StringComparison.Ordinal)||local.RenderedUserPrompt.IndexOf(previous!,StringComparison.Ordinal)<0||local.RenderedUserPrompt.IndexOf(previous!,StringComparison.Ordinal)!=local.RenderedUserPrompt.LastIndexOf(previous!,StringComparison.Ordinal)))throw new LocalDotHoldException();
        var evidence=new PreparedWriterEvidence(template.Name,template.Version,Sha(templateText),
            Encoding.UTF8.GetByteCount(local.RenderedSystemPrompt),Sha(local.RenderedSystemPrompt),
            Encoding.UTF8.GetByteCount(local.RenderedUserPrompt),Sha(local.RenderedUserPrompt),
            Sha(local.RenderedSystemPrompt+"\0"+local.RenderedUserPrompt),local.WriterInputTokens,budget.AvailableForPrompt,
            local.WriterInputTokens<=budget.AvailableForPrompt,fields,priorEmpty,hiddenEmpty,continuation?"source-bound-continuation-writer-v1":"source-bound-writer-v1",
            continuation?Sha(previous!):null,continuation?Sha(contract.ChapterTitle!):null,continuation?local.ReviewContext is null&&local.RepairContext is null:null);
        return new(local,evidence);
    }
    // Public result is hashes/lengths and field booleans only. No session, trace, task, or dispatch can be created here.
    public static async Task<PreparedWriterEvidence> PreviewPreparedWriterAsync(ChapterContract contract,
        IPromptTemplateProvider provider,IPromptTemplateRenderer renderer,ITokenCounter counter,CancellationToken ct)
        => (await RenderPreparedWriterAsync(contract,TokenBudget.CreateDefault(),provider,renderer,counter,ct)).Evidence;

    public static async Task<PreparedWriterEvidence> PreviewPreparedContinuationWriterAsync(ChapterContract contract,string previous,
        IPromptTemplateProvider provider,IPromptTemplateRenderer renderer,ITokenCounter counter,CancellationToken ct)
        => (await RenderPreparedWriterAsync(contract,TokenBudget.CreateDefault(),provider,renderer,counter,ct,previous)).Evidence;

    public sealed record PreparedWriterInput(PreparedWriterEvidence Evidence, string SystemPrompt, string UserPrompt);

    public static async Task<PreparedWriterInput> CompileMixedContinuationInputAsync(ChapterContract contract, string previous,
        IPromptTemplateProvider provider, IPromptTemplateRenderer renderer, ITokenCounter counter, CancellationToken ct)
    {
        if (contract.CollaborationPredecessor is null)
            throw new LocalDotHoldException();
        var built = await RenderPreparedWriterAsync(contract, TokenBudget.CreateDefault(), provider, renderer, counter, ct, previous);
        return new(built.Evidence with { CompilerVersion = "source-bound-mixed-continuation-writer-v1" },
            built.Context.RenderedSystemPrompt!, built.Context.RenderedUserPrompt!);
    }

    private async Task<bool> ExecuteSourceBoundAsync(DraftPipelineContext context,CancellationToken ct)
    {
        var contract=context.Contract!;
        if(contract.CollaborationPredecessor is not null||
           !LocalDotPhases.HasSession||context.TaskId is not Guid task||context.Trace is not { } trace||
           context.CheckApprovedFirstChapterTargetAsync is null||!await context.CheckApprovedFirstChapterTargetAsync(ct)||
           !LocalIdentityPolicyPin.RoleWriterAllowed(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber,contract.ContinuitySourcePolicy)||
           !LocalIdentityPolicyPin.RoleLifecycleExecution(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber)||
           context.Options is not null||context.RecoveryWriterInstruction is not null||
           context.OriginalEvidence.Count!=0||context.OriginalFactIds.Count!=0||context.ReviewOnlyConstraints.Count!=0||
           context.RepairContext is not null||context.ReviewContext is not null||context.DraftText is not null||
           context.DraftSummary is not null||context.OpeningScene is not null||context.RenderedSystemPrompt is not null||
           context.RenderedUserPrompt is not null||context.ParagraphReview is not null||context.Budget is not { } budget||
           budget.ModelContextWindow!=128000||budget.ReservedForOutput!=8000)
            throw new LocalDotHoldException();
        var approval=NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
        if(!approval.SourceBound||approval.ActiveBinding.TaskId!=task||!approval.MatchesSealedAdmission())throw new LocalDotHoldException();
        string? previous=null;
        if(approval.ContinuationBound){
            if(context.PromptVariables.Count!=1||!context.PromptVariables.TryGetValue("previous_chapter_tail",out previous)||
               contract.SelectedPredecessors is not {Length:>0} pins||pins.Length!=approval.Value.Prior.Length||
               pins.Where((p,i)=>p.ChapterId!=approval.Value.Prior[i].ChapterId||p.TaskId!=approval.Value.Prior[i].TaskId||p.Version!=approval.Value.Prior[i].Version||
                 !string.Equals(p.FinalSha256,approval.Value.Prior[i].FinalSha256,StringComparison.OrdinalIgnoreCase)||!string.Equals(p.SummarySha256,approval.Value.Prior[i].SummarySha256,StringComparison.OrdinalIgnoreCase)).Any())throw new LocalDotHoldException();
        }else if(context.PromptVariables.Count!=0)throw new LocalDotHoldException();
        var built=await RenderPreparedWriterAsync(contract,budget,_templateProvider,_renderer,_tokenCounter,ct,previous);
        if(approval.ContinuationBound&&!approval.MatchesContinuationWriterOffer(built.Evidence.OfferPayloadSha256))throw new LocalDotHoldException();
        var local=built.Context;var evidence=built.Evidence;
        if(!evidence.FitsBudget){context.ShouldAbort=true;context.FailureCode="INPUT_TOO_LARGE";context.State=DraftState.Failed;return false;}
        if(approval.ContinuationBound)context.PromptVariables.Clear();
        foreach(var kv in local.PromptVariables)context.PromptVariables.Add(kv.Key,kv.Value);
        context.ReviewContext=local.ReviewContext;context.RepairContext=local.RepairContext;
        RecordVisibility(context,"原创章节自动隔离已启用。全书简介、大纲、旧卡、世界规则和伏笔仅供评审。请核对章计划中的必要限制。");
        context.RenderedSystemPrompt=local.RenderedSystemPrompt;context.RenderedUserPrompt=local.RenderedUserPrompt;
        context.WriterInputTokens=local.WriterInputTokens;
        trace.RequiredSummaryEvidenceProtocol=ChapterSummaryEvidence.Protocol;
        trace.WriterInput=new(evidence.TemplateName,evidence.TemplateVersion,evidence.TemplateSha256.ToUpperInvariant(),context.RenderedSystemPrompt!,
            context.RenderedUserPrompt!,evidence.Fields.ToList(),context.WriterInputTokens,budget.AvailableForPrompt);
        context.State=DraftState.Generating;
        return true;
    }

    private static bool HasValue(Dictionary<string, string> vars, string key) =>
        vars.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value);

    private static void EnsureDefaults(Dictionary<string, string> vars)
    {
        string[] allKeys =
        [
            "project_summary", "outline_summary", "recent_summaries",
            "character_cards", "world_rules", "style_requirement",
            "scene_goal", "plan_summary", "must_include_points", "narrative_perspective",
            "conflict", "emotion_curve", "chapter_boundary",
            "reserved_future_beats", "novel_context", "reference_text",
            "reference_focus", "reference_strength", "timeline_events",
            "character_states", "recent_soft_states", "immutable_facts",
            "generation_mode_header", "novel_ending", "novel_character_end_states",
            "novel_style_summary", "branch_context", "divergence_policy",
            "active_plot_threads", "previous_chapter_tail", "knowledge_ledger"
        ];
        foreach (var key in allKeys)
            vars.TryAdd(key, string.Empty);
    }

    private static void BuildViews(DraftPipelineContext context, Dictionary<string, string> variables)
    {
        var contract = context.Contract!;
        var background = BuildReviewContext(variables);
        var constraints = string.Join("\n", context.ReviewOnlyConstraints);
        if (contract.GenerationMode != GenerationMode.Original && contract.Disclosures is null)
        {
            context.RepairContext = background;
            context.ReviewContext = string.IsNullOrEmpty(constraints) ? background
                : $"{background}\n\n### 角色行为限制（仅评审核对）\n{constraints}";
            return;
        }

        var timeline = variables["timeline_events"];
        // Start with a closed set. New prompt variables must be reviewed before entering either writing path.
        string[] permitted = ["previous_chapter_tail", "narrative_perspective", "style_requirement",
            "scene_goal", "plan_summary", "must_include_points", "conflict", "emotion_curve",
            "chapter_boundary", "generation_mode_header"];
        foreach (var key in variables.Keys.ToArray())
            if (!permitted.Contains(key, StringComparer.OrdinalIgnoreCase))
                variables[key] = string.Empty;

        if (contract.Disclosures is not { } limits)
        {
            foreach (var (field, value) in context.OriginalEvidence)
                variables[field] = value;
            variables["timeline_events"] = timeline;
            variables["reference_text"] = contract.ReferenceText ?? string.Empty;
            variables["reference_focus"] = BuildReferenceFocusText(contract.ReferenceFocus);
            variables["reference_strength"] = BuildReferenceStrengthText(contract.ReferenceStrength);
            variables["chapter_boundary"] += "\n服从本章明确要求与例外。不得由在场推断相识、由现象断定原因，或自行补全规则解法。";
            context.RepairContext = BuildReviewContext(variables);
            context.ReviewContext = $"""
                ## 原创章节核对资料（disclosure-v2）
                以本章明确计划和已发生的正文为准。背景设定、旧卡、强制规则和待回收伏笔用于检查矛盾，
                不表示角色知情、允许说出、读者已知或必须在本章解释。未验证摘要不可推翻正文。
                {background}
                {constraints}

                ## 写作侧采用的前文引文
                正文中的否定、推测和说话人必须保留。若原文与设定冲突，指出冲突，不得要求写手按未揭示设定补写答案。
                {variables["recent_summaries"]}
                {variables["character_states"]}
                {variables["immutable_facts"]}
                """;
            RecordVisibility(context, "原创章节自动隔离已启用。全书简介、大纲、旧卡、世界规则和伏笔仅供评审。请核对章计划中的必要限制。");
            return;
        }

        var expressions = string.Join("\n", limits.Select((r, index) =>
            $"{index + 1}. 【{r.Actor}】允许的言行及限制：{r.Expression}；读者最多可知：{r.ReaderLimit}"));
        variables["character_cards"] = $"第 {contract.ChapterNumber} 章作者确认的边界，未授权的因果和身份不得补全。\n{expressions}";
        // round3: 台账触发命中在信息边界模式下同样注入写手（仅Confirmed+WriterVisible）
        if (context.OriginalEvidence.TryGetValue("knowledge_ledger", out var ledger) && !string.IsNullOrWhiteSpace(ledger))
            variables["knowledge_ledger"] = ledger;
        var knowledge = string.Join("\n", limits.Select((r, index) =>
            $"{index + 1}. 【{r.Actor}】知情情况：{r.Knowledge}"));
        context.RepairContext = BuildReviewContext(variables);
        context.ReviewContext = $"""
            ## 仅供比对的资料（disclosure-v1）
            下列背景可能包含未来答案、混合设定和未确认推测。不得据此认定角色已经知情、可以说出或本章必须揭示。
            {background}
            {constraints}

            ## 作者本章明确边界
            {expressions}
            {knowledge}
            知道不等于能说。逐项核对说话人、行为、发生时点和读者能得出的结论，以作者本章明确例外为准。
            """;
        RecordVisibility(context, "本章信息边界 v1 已启用。角色旧卡、强制规则、简介、大纲、摘要和伏笔仅供评审。请核对本章允许的表现。");
    }

    private static void RecordVisibility(DraftPipelineContext context, string note)
    {
        if (context.Trace is not { } trace) return;
        trace.MaterialNotes.Add(note);
        for (var i = 0; i < trace.Materials.Count; i++)
        {
            var material = trace.Materials[i];
            if (material.PromptField is not { } field || context.OriginalFactIds.Contains(material.Id)) continue;
            trace.Materials[i] = material with { PromptField = null, Reason = field == "recent_soft_states"
                ? "待确认状态未采用" : "仅供评审核对，未发给写手或局部修复" };
        }
    }

    private static string BuildReviewContext(Dictionary<string, string> variables)
    {
        (string Key, string Heading)[] sections =
        [
            ("previous_chapter_tail", "上一章正文证据"),
            ("project_summary", "项目设定与简介"),
            ("outline_summary", "当前大纲方向"),
            ("recent_summaries", "近期已写情节"),
            ("timeline_events", "已发生事件"),
            ("character_states", "已锁定的人物与世界状态"),
            ("immutable_facts", "不可改写的事实"),
            ("character_cards", "角色"),
            ("world_rules", "世界规则"),
            ("active_plot_threads", "伏笔及回收边界"),
            ("knowledge_ledger", "知识台账（谁知道什么）"),
            ("narrative_perspective", "叙述视角"),
            ("style_requirement", "文风要求"),
            ("novel_ending", "原著承接依据"),
            ("novel_character_end_states", "原著人物状态"),
            ("divergence_policy", "原著偏离策略"),
        ];
        return string.Join("\n\n", sections
            .Where(section => !string.IsNullOrWhiteSpace(variables[section.Key]))
            .Select(section => $"### {section.Heading}\n{variables[section.Key]}"));
    }

    private static string FormatStyleRequirement(Domain.Entities.StyleProfile? profile)
    {
        if (profile is null) return string.Empty;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile.Tone)) parts.Add($"语调：{profile.Tone}");
        if (!string.IsNullOrWhiteSpace(profile.SentenceLengthPreference)) parts.Add($"句式：{profile.SentenceLengthPreference}");
        if (!string.IsNullOrWhiteSpace(profile.DialogueRatio)) parts.Add($"对话比例：{profile.DialogueRatio}");
        if (!string.IsNullOrWhiteSpace(profile.DescriptionDensity)) parts.Add($"描写密度：{profile.DescriptionDensity}");
        if (!string.IsNullOrWhiteSpace(profile.ForbiddenExpressions)) parts.Add($"禁用表达：{profile.ForbiddenExpressions}");
        return parts.Count > 0 ? string.Join("；", parts) : string.Empty;
    }

    private static string BuildReferenceFocusText(string? value) => value switch
    {
        "Emotion" => "主要参考情绪氛围，例如紧张、暧昧、压抑、悲伤或释然的推进方式。",
        "Dialogue" => "主要参考对话方式，例如句子长短、停顿、含蓄程度、攻防节奏和人物回应方式。",
        "NarrativeRhythm" => "主要参考叙事节奏，例如铺垫、转场、悬念释放和段落推进速度。",
        "StyleTexture" => "主要参考文风质感，例如描写密度、句式倾向、画面感和语言颗粒度。",
        "SceneStructure" => "主要参考场景结构，例如开场、推进、转折、收束的组织方式。",
        "InteractionTension" => "主要参考人物互动张力，例如关系拉扯、潜台词、试探与情绪变化。",
        _ => string.Empty
    };

    private static string BuildReferenceStrengthText(string? value) => value switch
    {
        "Low" => "轻度参考：只吸收大方向，优先遵循本章大纲与项目事实。",
        "High" => "强参考：明显吸收所选参考维度，但仍不得复述、改写或照搬片段内容。",
        "Medium" => "中度参考：在所选维度上适当靠近参考片段，同时保持本项目原有设定和剧情。",
        _ => string.Empty
    };
}
