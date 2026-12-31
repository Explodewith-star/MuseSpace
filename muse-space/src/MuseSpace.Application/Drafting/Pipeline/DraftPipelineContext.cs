using MuseSpace.Contracts.Chapters;

namespace MuseSpace.Application.Drafting.Pipeline;

/// <summary>
/// RE S1-4: Pipeline 执行过程中的可变上下文，在各 Step 间传递。
/// Contract 和 Budget 由 ContractBuildStep / TokenBudgetStep 设置。
/// </summary>
public sealed class DraftPipelineContext
{
    // ── 输入标识 ──

    public Guid ProjectId { get; init; }
    public Guid ChapterId { get; init; }
    public Guid OutlineId { get; init; }
    public Guid? TaskId { get; init; }
    public Guid? RequestId { get; init; }
    public uint? ExpectedChapterVersion { get; init; }
    public Func<string, CancellationToken, Task>? ReportStageAsync { get; init; }
    public string? FailureCode { get; set; }
    public IReadOnlyList<DimensionScore> ValidationScores { get; set; } = [];

    /// <summary>调用方传入的生成选项（可为 null）</summary>
    public GenerateChapterDraftRequest? Options { get; init; }

    /// <summary>Assigned by the dedicated server-side job, never by ordinary request binding.</summary>
    public string? ContinuitySourcePolicy { get; init; }

    // Only the protected, independently verified job supplies its prebuilt writer-only contract.
    public bool UsesApprovedFirstChapterProjection { get; init; }
    public string? ApprovedCh2PredecessorText { get; init; }
    public bool UsesApprovedWriterInputs => UsesApprovedFirstChapterProjection ||
        Contract?.ContinuitySourcePolicy == ChapterContract.ApprovedCh2Predecessor;
    public Func<CancellationToken, Task<bool>>? CheckApprovedFirstChapterTargetAsync { get; init; }

    // ── 由 Steps 逐步填充 ──

    /// <summary>章节契约（由 ContractBuildStep 设置）</summary>
    public ChapterContract? Contract { get; set; }

    /// <summary>Token 预算分配（由 TokenBudgetStep 设置）</summary>
    public TokenBudget? Budget { get; set; }

    // ── 流转状态 ──

    /// <summary>当前状态</summary>
    public DraftState State { get; set; } = DraftState.Created;

    /// <summary>是否应中止 Pipeline</summary>
    public bool ShouldAbort { get; set; }

    /// <summary>中止原因</summary>
    public string? AbortReason { get; set; }

    // ── Prompt 段落（由各 ContextStep 填充） ──

    /// <summary>各段落变量字典，最终合并渲染为 Prompt</summary>
    public Dictionary<string, string> PromptVariables { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>渲染后的 System Prompt（由 PromptCompileStep 设置）</summary>
    public string? RenderedSystemPrompt { get; set; }

    /// <summary>渲染后的 User Prompt（由 PromptCompileStep 设置）</summary>
    public string? RenderedUserPrompt { get; set; }
    public string? RecoveryWriterInstruction { get; init; }

    // Source steps populate only the portions supported by earlier prose or the current plan.
    public Dictionary<string, string> OriginalEvidence { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<Guid> OriginalFactIds { get; } = [];
    public List<string> ReviewOnlyConstraints { get; } = [];
    public DraftParagraphAudit? ParagraphReview { get; set; }
    public IReadOnlyList<int> RepairPointIndexes { get; set; } = [];
    public IReadOnlyList<string> RepairDimensions { get; set; } = [];
    public string? RepairContext { get; set; }

    /// <summary>Never forward this material or model-generated explanations to a scoped repair.</summary>
    public string? ReviewContext { get; set; }

    /// <summary>锁定规则（标题+硬违规短语），供评审确定性 rule_compliance 维度。</summary>
    public List<(string Title, string? ForbiddenPhrases)> LockedRules { get; } = [];
    /// <summary>锁定/硬规则（标题/描述/边界），供评审规则预埋校验（显形前物象埋点）。</summary>
    public List<(string Title, string? Description, string? Boundary)> RuleAnchors { get; } = [];
    /// <summary>本章出场人物状态（姓名/伤势/体温），供评审状态矛盾检测。</summary>
    public List<(string Name, string? InjuryState, string? BodyTemperature)> ParticipantStates { get; } = [];
    /// <summary>生产提示（伏笔应回收/逾期等建议级信息，进评审 ProgramChecks 不阻断）。</summary>
    public List<string> ProductionNotes { get; } = [];
    /// <summary>前章定稿（章号+正文），供评审跨章复用/标志动作统计。</summary>
    public List<(int Number, string Text)> PriorFinals { get; } = [];
    /// <summary>本大纲人物名（复用检测白名单，人名不误报）。</summary>
    public List<string> CharacterNames { get; } = [];
    /// <summary>登记了标志动作的人物（姓名+逗号分隔短语），供评审超频提示。</summary>
    public List<(string Name, string SignatureActions)> SignatureOwners { get; } = [];
    /// <summary>身份表行（姓名/身份类型/生死），供评审身份硬冲突阻断检测。</summary>
    public List<(string Name, string? IdentityType, string? LifeStatus)> IdentityRows { get; } = [];
    /// <summary>已确认写手可见台账事实（人物/事实），供评审记忆串户硬检测。真相条目不入。</summary>
    public List<(string CharacterName, string Fact)> LedgerFacts { get; } = [];

    public int WriterInputTokens { get; set; }
    public int WriterOutputTokens { get; set; }

    // ── 草稿输出 ──

    /// <summary>LLM 生成的草稿正文</summary>
    public string? DraftText { get; set; }

    // Not a chapter, saved draft or source for downstream facts.
    public string? OpeningScene { get; set; }

    /// <summary>LLM 自我摘要（经过 Grounding 校正后的）</summary>
    public string? DraftSummary { get; set; }

    // ── 验证/修复 ──

    /// <summary>验证失败原因列表</summary>
    public List<string> ValidationIssues { get; } = [];

    public bool DraftValidated { get; set; }
    public bool RequiresReview { get; set; }

    /// <summary>已执行的修复轮次</summary>
    public int RepairRounds { get; set; }

    /// <summary>最大修复轮次</summary>
    public int MaxRepairRounds { get; set; } = 2; // round3: 多blocker一轮修不完，默认2轮仍有界

    // ── 诊断 ──

    /// <summary>各步骤执行耗时 (ms)</summary>
    public Dictionary<string, long> StepTimings { get; } = [];
    public ChapterDraftTraceResponse? Trace { get; init; }
    public Func<CancellationToken, Task>? SaveTraceAsync { get; init; }

    /// <summary>Pipeline 级别的取消令牌</summary>
    public CancellationToken CancellationToken { get; init; }

}
