> ⚠️ **AI 必读（修改草稿生成相关代码前必须先阅读）**
> 本计划已于 2026-05-25 完整实现并通过端到端验证。
> 修改 Pipeline Steps、ChapterDraftJob、SemanticJudge 或任何草稿生成相关代码前，
> 请先阅读同目录的 **[03-RE-ImplementationGuide.md](./03-RE-ImplementationGuide.md)**。
> 该文档包含：❌ 不可破坏的核心不变量、步骤间数据流契约、已知坑点及扩展规范。
> 忽略该文档可能导致 Pipeline 静默失效或历史 P0 问题复现。

# RE: 草稿生成管道重构实施计划

> 代号：RE（Refactor Engine）
> 阶段定位：替代现有 ChapterDraftJob / StoryContextBuilder / DraftVerifier 管道，从根本上解决章节生成错乱、内容与规划不符、角色对应不上、前后不连贯等长期问题。
>
> 设计原则：
> 1. **分而治之**——将一次性大 Prompt 拆为分阶段结构化管道
> 2. **AI 不可能写出它看不到的东西**——物理隔离优于指令约束
> 3. **Contract 驱动**——生成与验证共享同一份结构化契约
> 4. **零新框架包**——手写 Pipeline + Scrutor 批量注册，不引入 MediatR

---

## 0. 决策记录

| 决策点 | 选择 | 理由 |
|--------|------|------|
| Pipeline 框架 | 手写 `IDraftPipelineStep` + Scrutor | MediatR 非完全开源商用；Scrutor 已在项目中 |
| Token 计数 | SharpToken 包 | 精确 BPE 计数，支持主流模型 tokenizer |
| SemanticJudge 模型 | 与生成使用相同模型 | 一致性最好，不引入额外模型管理 |
| 验证最终失败 | 拒绝保存 → `AwaitingReview` | 严格阻止错误传播到下游章节 |
| 新旧管道切换 | 直接替换 | 不维护两套代码 |
| 增强步骤失败 | 标记 `PartiallyProcessed` | 精细状态管理，允许手动重跑 |
| Contract 时机 | 即时构建 + 持久化 JSON 快照 | 保证基于最新数据；重试时复用 |

---

## 1. 问题清单（本次重构需解决）

### P0 — 根因级

| 编号 | 问题 | 直接后果 |
|------|------|---------|
| P0-1 | FutureBeats 注入 Prompt 形成"终点引力" | 章节生成错乱的核心根因 |
| P0-2 | 验证失败仍保存草稿 → 错误级联 | 后续章节继承已知有问题的内容 |
| P0-3 | DraftSummary 直接信任 LLM 自我总结 → 幻觉传播 | 前后章节不连贯 |

### P1 — 高优先级

| 编号 | 问题 | 直接后果 |
|------|------|---------|
| P1-1 | 无 Token 预算管理 | 约束被截断/忽略 |
| P1-2 | KeyCharacterIds 指向被大纲隔离的角色 | 关键角色在 Prompt 中缺席 |
| P1-3 | String Dictionary 传参全程无类型检查 | 参数丢失无报错 |
| P1-4 | 硬编码关键词（恐怖体裁）+ 硬编码地点列表 | 非恐怖体裁验证形同虚设 |

### P2 — 中优先级

| 编号 | 问题 | 直接后果 |
|------|------|---------|
| P2-1 | AlignmentChecker 只检查前 500 字 | 后半段跑偏检测不到 |
| P2-2 | 角色名精确匹配（事件/事实提取） | 角色关系事实积累不完整 |
| P2-3 | 锚点与 SceneGoal 矛盾时 LLM 无法选择 | 开头衔接混乱 |
| P2-4 | 后处理全串行阻塞（批量模式） | 效率极低 |

### P3 — 改善级

| 编号 | 问题 | 直接后果 |
|------|------|---------|
| P3-1 | LlmProviderSelector Scoped 生命周期与 Hangfire 冲突 | 每个 Job 手动调用 |
| P3-2 | PromptTemplateProvider 每次磁盘 IO 无缓存 | 性能浪费 |
| P3-3 | Feature Flag 覆盖不一致 | 调试不便 |
| P3-4 | BatchDraftRecoveryService 恢复次数上限过低 | 短暂抖动导致批量任务标记失败 |
| P3-5 | ChapterDraftJob 是 320+ 行上帝方法 | 极难维护和测试 |

---

## 2. 架构设计

### 2.1 总体管道流程

```
用户触发生成（API / Hangfire）
    │
    ▼
┌─────────────────────────────────────────┐
│ Draft Pipeline（IDraftPipelineStep 链）   │
│                                         │
│  Step 10: ContractBuildStep             │  ← 构建 ChapterContract + 持久化
│  Step 20: TokenBudgetStep               │  ← 分配各段落 Token 预算
│  Step 30: CharacterContextStep          │  ← 按 Contract 加载角色
│  Step 31: TimelineContextStep           │  ← 加载事件线
│  Step 32: WorldRuleContextStep          │  ← 加载世界规则
│  Step 33: ContinuityContextStep         │  ← 加载衔接锚点 + 近期摘要
│  Step 34: FactContextStep              │  ← 加载正典事实
│  Step 35: NovelContextStep             │  ← 加载原著片段（条件激活）
│  Step 40: PromptCompileStep             │  ← 渲染 Prompt（含预算裁剪）
│  Step 50: LlmGenerateStep              │  ← 调用 LLM
│  Step 60: StructuralValidateStep        │  ← 基础结构校验
│  Step 70: SemanticJudgeStep             │  ← LLM-as-Judge 多维度验证
│  Step 75: TargetedRepairStep           │  ← 定向段落修复（条件触发）
│  Step 80: SummaryGroundStep            │  ← DraftSummary 事实性校验
│  Step 90: CommitStep                   │  ← 写入 DB + 状态转换
│                                         │
└─────────────────────────────────────────┘
    │
    ▼
Post-process Saga（批量模式同步 / 单章模式异步）
    ├─ 必须步骤：EventExtraction → FactExtraction
    └─ 增强步骤（并行）：PlotTracking / CharacterCheck / StyleCheck
```

### 2.2 核心数据模型

#### ChapterContract — 生成与验证的共享协议

```csharp
public sealed record ChapterContract
{
    // ── 身份 ──
    public Guid ProjectId { get; init; }
    public Guid ChapterId { get; init; }
    public Guid OutlineId { get; init; }
    public int ChapterNumber { get; init; }
    public string Title { get; init; } = "";

    // ── 正面约束（要写什么）──
    public string SceneGoal { get; init; } = "";
    public List<string> MustHitBeats { get; init; } = [];
    public string? Conflict { get; init; }
    public string? EmotionArc { get; init; }

    // ── 空间约束 ──
    public List<string> AllowedLocations { get; init; } = [];

    // ── 角色约束 ──
    public List<Guid> MustAppearCharacters { get; init; } = [];
    public List<Guid> MayAppearCharacters { get; init; } = [];
    public List<Guid> MustNotAppearCharacters { get; init; } = [];

    // ── 信息边界 ──
    public ChapterRevealLevel MaxRevealLevel { get; init; }
    public List<string> ForbiddenConcepts { get; init; } = [];
    public GenerationMode Mode { get; init; }
    public DivergencePolicy DivergencePolicy { get; init; }

    // ── 衔接 ──
    public string? PreviousChapterTail { get; init; }
    public string? PreviousChapterSummary { get; init; }

    // ── 验证专用（不注入 Prompt）──
    [JsonIgnore]
    public List<FutureChapterSignature> FutureSignatures { get; init; } = [];
    [JsonIgnore]
    public string CurrentPlanText { get; init; } = "";
}
```

#### DraftPipelineContext — 管道共享状态

```csharp
public sealed class DraftPipelineContext
{
    // 输入
    public Guid ProjectId { get; init; }
    public Guid ChapterId { get; init; }
    public Guid? UserId { get; init; }

    // Phase 1: 由各 Step 逐步填充
    public ChapterContract? Contract { get; set; }
    public TokenBudget? Budget { get; set; }
    public CharacterContext? Characters { get; set; }
    public TimelineContext? Timeline { get; set; }
    public WorldRuleContext? WorldRules { get; set; }
    public ContinuityContext? Continuity { get; set; }
    public FactContext? Facts { get; set; }
    public NovelContext? Novel { get; set; }

    // Phase 2: Generation
    public string? SystemPrompt { get; set; }
    public string? UserPrompt { get; set; }
    public string? RawOutput { get; set; }
    public string? DraftText { get; set; }
    public string? DraftSummary { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }

    // Phase 3: Validation
    public ValidationVerdict? Verdict { get; set; }
    public int RepairAttempts { get; set; }
    public const int MaxRepairAttempts = 2;

    // 管道控制
    public bool ShouldAbort { get; set; }
    public string? AbortReason { get; set; }
    public DraftState FinalState { get; set; } = DraftState.Idle;
}
```

#### TokenBudget — 分层 Token 预算

```csharp
public sealed class TokenBudget
{
    public int ModelMaxTokens { get; init; }
    public int ReservedForOutput { get; init; } = 4096;
    public int AvailableForInput => ModelMaxTokens - ReservedForOutput;

    private readonly List<BudgetSlot> _slots = [];

    public void Allocate(string name, BudgetPriority priority, int maxTokens, bool required = false);
    public TokenAllocationPlan Resolve();
}

public enum BudgetPriority
{
    P0_MustInclude = 0,   // SceneGoal, MustHitPoints, ChapterBoundary
    P1_Critical = 1,      // 关键角色卡, 上一章锚点
    P2_Important = 2,     // 世界规则, 近期事件, 不可变事实
    P3_Supplementary = 3, // 原著片段, 伏笔, 软状态
    P4_Optional = 4,      // 文风参考, 大纲摘要
}
```

### 2.3 手写 Pipeline 框架

```csharp
// ── 接口定义（Application 层）──

public interface IDraftPipelineStep
{
    /// <summary>执行顺序（升序）</summary>
    int Order { get; }

    /// <summary>是否在当前上下文中激活</summary>
    bool ShouldExecute(DraftPipelineContext context);

    /// <summary>执行步骤逻辑</summary>
    Task ExecuteAsync(DraftPipelineContext context, CancellationToken ct);
}

// ── 管道执行器（Infrastructure 层）──

public sealed class DraftPipeline
{
    private readonly IEnumerable<IDraftPipelineStep> _steps;
    private readonly ILogger<DraftPipeline> _logger;

    public DraftPipeline(IEnumerable<IDraftPipelineStep> steps, ILogger<DraftPipeline> logger)
    {
        _steps = steps;
        _logger = logger;
    }

    public async Task<DraftPipelineContext> RunAsync(DraftPipelineContext context, CancellationToken ct)
    {
        foreach (var step in _steps.OrderBy(s => s.Order))
        {
            if (context.ShouldAbort) break;
            if (!step.ShouldExecute(context)) continue;

            _logger.LogInformation("[DraftPipeline] Executing {Step}", step.GetType().Name);
            await step.ExecuteAsync(context, ct);
        }
        return context;
    }
}

// ── DI 注册（Scrutor 批量）──

services.Scan(scan => scan
    .FromAssemblyOf<ContractBuildStep>()
    .AddClasses(c => c.AssignableTo<IDraftPipelineStep>())
    .AsImplementedInterfaces()
    .WithScopedLifetime());
services.AddScoped<DraftPipeline>();
```

### 2.4 状态机

```
DraftState 枚举及合法转换：

  Idle ──→ ContractReady ──→ Generating ──→ Validating
                                               │
                              ┌─────────────────┤
                              ▼                 ▼
                          Repairing        Committed
                              │                 │
                              ▼                 ▼
                          Validating      PostProcessing
                                                │
                                     ┌──────────┼──────────┐
                                     ▼          ▼          ▼
                                Completed  PartiallyProcessed  Failed

  验证/修复最终失败 ──→ AwaitingReview

合法转换以静态 Dictionary 编码，非法转换抛 InvalidOperationException。
```

### 2.5 SemanticJudge 验证体系

```csharp
// 多维度评分，替代关键词匹配
public sealed class SemanticJudge
{
    // 评分维度（可配置）
    private static readonly JudgeDimension[] Dimensions =
    [
        new("goal_adherence",       "草稿是否只写了 SceneGoal 描述的内容", threshold: 0.7, blocker: true),
        new("character_fidelity",   "角色是否在允许列表内且行为符合设定",    threshold: 0.6, blocker: true),
        new("temporal_boundary",    "时间线是否在当前章节范围内",          threshold: 0.8, blocker: true),
        new("continuity",           "开头是否与上一章结尾自然衔接",        threshold: 0.5, blocker: false),
        new("reveal_compliance",    "信息揭示量是否超出允许等级",          threshold: 0.7, blocker: true),
    ];

    // 输入：ChapterContract（验证基准）+ 草稿全文
    // 输出：ValidationVerdict（各维度评分 + 整体 pass/fail + 修复指令）
}
```

### 2.6 定向段落修复

```
评分结果分流：
  - overall >= 0.7  → 通过（CommitStep）
  - 0.4 <= overall < 0.7 → 定向修复（TargetedRepairStep）
    - Judge 定位问题段落索引
    - 只重写问题段落（保留通过的段落）
    - 修复后再过一次 Judge
    - 最多 2 次修复尝试
  - overall < 0.4 → 拒绝（AwaitingReview）
```

### 2.7 Post-process Saga

```
必须步骤（阻塞，影响下一章上下文）：
  1. ChapterEventExtractionJob  → 失败则章节标记 PartiallyProcessed
  2. CanonFactExtractionJob     → 失败则章节标记 PartiallyProcessed

增强步骤（并行，不影响下一章）：
  3. PlotThreadTrackingJob      → 失败仅记录警告
  4. CharacterConsistencyCheckJob → 失败仅记录警告
  5. StyleConsistencyCheckJob    → 失败仅记录警告

批量模式：必须步骤完成后才推进下一章；增强步骤异步并行。
单章模式：必须步骤同步执行，增强步骤 Hangfire 异步入队。
```

---

## 3. 分阶段实施计划

### S0: 止血（阻断错误传播）

> 目标：在不重构架构的前提下，消除 P0 级问题。
> 依赖：无
> 改动范围：最小化

#### S0-1: FutureBeats 从 Prompt 物理移除

- **文件**：`prompts/drafting/scene-v1.md`
- **改动**：删除 `{{reserved_future_beats}}` 占位符及其说明段落
- **文件**：`SceneDraftSkill.cs`
- **改动**：变量字典中不再填充 `reserved_future_beats`
- **保留**：`ChapterDraftScope.ReservedFutureBeats` 数据仍然构建（供 DraftVerifier 验证使用），只是不注入 Prompt
- **验证**：生成的 `RenderedPrompt` 中不再包含后续章节具体内容

#### S0-2: 验证失败不保存

- **文件**：`ChapterDraftJob.cs`
- **改动**：当 DraftVerifier 三层重试 + AlignmentChecker 最终仍失败时：
  - 不写入 `Chapter.DraftText`
  - 设置 `Chapter.Status = ChapterStatus.AwaitingReview`（需新增枚举值）
  - 任务标记失败并附带具体违规描述
- **文件**：`Domain/Enums/ChapterStatus.cs`
- **改动**：新增 `AwaitingReview` 枚举值
- **前端影响**：章节列表中 `AwaitingReview` 状态需要对应 UI 处理（橙色标记 + 手动重试按钮）

#### S0-3: DraftSummary 交叉验证

- **文件**：`ChapterDraftJob.cs`（在 `chapter.DraftSummary = result.DraftSummary` 前）
- **改动**：新增简单比对——用 LLM 判断 DraftSummary 是否与 DraftText 一致，不一致则让 LLM 重新生成一句话摘要
- **新增文件**：`Infrastructure/Jobs/Internal/DraftSummaryGrounder.cs`

#### S0 验证清单

1. 生成第 1 章草稿 → 检查 RenderedPrompt 不含后续章节节拍内容
2. 构造一个必然验证失败的场景 → 确认草稿未写入 + 状态为 AwaitingReview
3. 构造一个 LLM 总结偏离实际内容的场景 → 确认 DraftSummary 被校正

---

### S1: 契约化 + Token 预算

> 目标：引入 ChapterContract 和 TokenBudget，替代松散的 string dictionary 传参。
> 依赖：S0（AwaitingReview 状态已存在）
> 改动范围：Application 层新增抽象 + Infrastructure 层新增实现

#### S1-1: 引入 SharpToken 包

- **位置**：`MuseSpace.Infrastructure.csproj`
- **包名**：`SharpToken`（MIT 许可）
- **新增文件**：`Infrastructure/Llm/SharpTokenCounter.cs`，实现 `Application/Abstractions/Llm/ITokenCounter.cs`

#### S1-2: 定义 ChapterContract

- **新增文件**：
  - `Application/Abstractions/Draft/ChapterContract.cs` — 契约值对象（见 2.2 设计）
  - `Application/Abstractions/Draft/IContractBuilder.cs` — 构建器接口
- **新增文件**：
  - `Infrastructure/Draft/ContractBuilder.cs` — 实现（从 ChapterDraftScopeBuilder 提炼逻辑）
- **改动**：`Chapter` 实体新增 `ContractSnapshot` 字段（`string?`，存 JSON）
- **数据库迁移**：新增 `chapters.contract_snapshot` 列（text, nullable）

#### S1-3: 定义 TokenBudget

- **新增文件**：
  - `Application/Abstractions/Draft/TokenBudget.cs`
  - `Application/Abstractions/Draft/BudgetPriority.cs`
  - `Application/Abstractions/Draft/BudgetSlot.cs`
  - `Application/Abstractions/Draft/TokenAllocationPlan.cs`

#### S1-4: 定义 DraftPipelineContext

- **新增文件**：
  - `Application/Abstractions/Draft/DraftPipelineContext.cs`
  - `Application/Abstractions/Draft/DraftState.cs`（枚举 + 状态转换规则）

#### S1-5: ContractBuilder 完整性校验

- ContractBuilder 在构建时做前置校验：
  - SceneGoal 不为空
  - MustAppearCharacters 中的 ID 均在当前大纲角色列表中（解决 P1-2）
  - 角色隔离逻辑在 Contract 构建阶段完成（不再由 ContextProvider 做）
- 校验失败 → `ShouldAbort = true`，管道短路

#### S1 验证清单

1. `dotnet build` 通过
2. ContractBuilder 单元测试：缺失 SceneGoal → 构建失败
3. ContractBuilder 单元测试：KeyCharacterIds 含无效 ID → 被排除
4. TokenBudget 单元测试：P0 段落超出 → 抛异常；P3 段落超出 → 截断
5. EF 迁移成功，`contract_snapshot` 列已存在

---

### S2: Pipeline 框架 + Context Providers

> 目标：拆分 StoryContextBuilder 为独立 Provider，用手写 Pipeline 串联。
> 依赖：S1（Contract + Budget + Context 定义已存在）
> 改动范围：Infrastructure 层核心重构

#### S2-1: Pipeline 框架搭建

- **新增文件**：
  - `Application/Abstractions/Draft/IDraftPipelineStep.cs` — 接口
  - `Infrastructure/Draft/DraftPipeline.cs` — 执行器
  - `Infrastructure/Draft/Steps/` — 目录

#### S2-2: ContractBuildStep（Order = 10）

- 从请求参数中提取 ProjectId + ChapterId
- 调用 ContractBuilder 构建 Contract
- 持久化 ContractSnapshot 到 Chapter
- 若 Contract 已存在且章节计划未变 → 复用

#### S2-3: TokenBudgetStep（Order = 20）

- 根据当前活跃 LLM 模型确定 ModelMaxTokens
- 按优先级分配各段落预算
- 将 AllocationPlan 写入 Context

#### S2-4: 拆分 ContextProvider Steps（Order = 30-39）

从 `StoryContextBuilder.BuildAsync()` 中提取为独立 Step：

| Step | 来源方法/逻辑 | 文件 |
|------|--------------|------|
| `CharacterContextStep` (30) | 角色查询 + 三层格式化 + 揭示等级裁剪 | `Steps/CharacterContextStep.cs` |
| `TimelineContextStep` (31) | 近期事件 + 不可逆事件 | `Steps/TimelineContextStep.cs` |
| `WorldRuleContextStep` (32) | 世界规则 + 揭示等级过滤 | `Steps/WorldRuleContextStep.cs` |
| `ContinuityContextStep` (33) | 近期摘要 + 上一章锚点 | `Steps/ContinuityContextStep.cs` |
| `FactContextStep` (34) | 正典事实 + 软状态 | `Steps/FactContextStep.cs` |
| `NovelContextStep` (35) | 原著片段（条件激活） | `Steps/NovelContextStep.cs` |

- **条件激活**：每个 Step 的 `ShouldExecute()` 根据 Contract 判断
  - `WorldRuleContextStep`：`contract.MaxRevealLevel > DailyOnly` 时才激活
  - `NovelContextStep`：`contract.Mode != Original` 且 SourceNovelId 存在时才激活

#### S2-5: PromptCompileStep（Order = 40）

- 从 Context 中各部分 + TokenAllocationPlan 渲染 Prompt
- 每段落按分配的 Token 预算截断
- **改进 PromptTemplateRenderer**：未匹配的 `{{variable}}` 替换为空字符串并记录警告
- 添加 Prompt 模板缓存（`MemoryCache`，5 分钟过期）

#### S2-6: LlmGenerateStep（Order = 50）

- 调用 `ILlmClient.ChatAsync()`
- 解析 JSON 输出，提取 `scene_text` 和 `summary`
- 写入 Context.DraftText 和 Context.DraftSummary

#### S2-7: CommitStep（Order = 90）

- 写入 Chapter.DraftText + Chapter.DraftSummary
- 状态转换：Generating → Committed → PostProcessing
- 记录 GenerationRecord

#### S2-8: 新版 ChapterDraftJob

- 替换原 `ChapterDraftJob.ExecuteAsync()` 为：
  1. 构建 DraftPipelineContext
  2. 调用 `DraftPipeline.RunAsync()`
  3. 根据 Context.FinalState 执行后处理或报错
- 从 320+ 行缩减为 ~50 行编排

#### S2-9: 迁移 BatchChapterDraftJob

- 内部仍调用 ChapterDraftJob（不直接操作 Pipeline）
- 后处理改为 Saga 模式（见 2.7 设计）
- 增强步骤失败 → `PartiallyProcessed`

#### S2-10: 清理旧代码

- **删除**：`StoryContextBuilder.cs`（已拆分为 6 个 Step）
- **删除**：`ChapterDraftScopeBuilder.cs`（逻辑合并入 ContractBuilder）
- **删除**：`ChapterDraftScope.cs`（替换为 ChapterContract）
- **保留**：`IStoryContextBuilder` 接口标记 `[Obsolete]`，如有其他调用方可通过适配器过渡

#### S2 验证清单

1. `dotnet build` 通过
2. Pipeline 集成测试：Mock LLM → 验证每个 Step 按顺序执行
3. 单章生成端到端测试：生成 + 保存 + Contract 快照已持久化
4. 批量生成端到端测试：3 章连续生成，必须步骤同步，增强步骤异步
5. 旧测试类迁移：`StoryContextBuilderTests` → 各 Provider Step 测试
6. `ChapterDraftScopeBuilderTests` → `ContractBuilderTests`

---

### S3: 智能验证 + 定向修复

> 目标：替代关键词 DraftVerifier，引入 LLM-as-Judge 语义验证 + 段落级修复。
> 依赖：S2（Pipeline 框架已就位）

#### S3-1: SemanticJudge 实现

- **新增文件**：
  - `Application/Abstractions/Draft/ValidationVerdict.cs`
  - `Application/Abstractions/Draft/JudgeDimension.cs`
  - `Infrastructure/Draft/SemanticJudge.cs`
- **输入**：ChapterContract（验证基准）+ 草稿全文
- **Prompt 设计**：将 Contract 的正面/反面约束结构化传给 Judge，要求按维度评分
- **输出**：各维度 0-1 评分 + 违规证据 + 修复指令

#### S3-2: StructuralValidateStep（Order = 60）

- 零 LLM 成本的基础校验：
  - 字数 ≥ 1500
  - JSON 格式合法（scene_text 非空）
  - 出现在 MustNotAppearCharacters 中的角色名不出现在文本中
- 通过后才进入 SemanticJudge

#### S3-3: SemanticJudgeStep（Order = 70）

- 调用 SemanticJudge
- 根据 Verdict 决定下一步：
  - overall ≥ 0.7 → 通过
  - 0.4 ≤ overall < 0.7 → 触发 TargetedRepairStep
  - overall < 0.4 → ShouldAbort = true，FinalState = AwaitingReview

#### S3-4: TargetedRepairStep（Order = 75）

- **新增文件**：`Infrastructure/Draft/Steps/TargetedRepairStep.cs`
- 解析 Verdict 中的问题段落位置
- 只重写问题段落（保留通过的段落）
- 修复后重新执行 SemanticJudgeStep
- 最多 2 次修复（`MaxRepairAttempts = 2`）
- 2 次仍失败 → AwaitingReview

#### S3-5: SummaryGroundStep（Order = 80）

- **新增文件**：`Infrastructure/Draft/Steps/SummaryGroundStep.cs`
- 对 LLM 输出的 DraftSummary 做事实性校验
- 不一致则让 LLM 基于实际草稿内容重新生成摘要

#### S3-6: 清理旧验证代码

- **删除**：`DraftVerifier.cs`（替换为 SemanticJudge）
- **删除**：`SceneGoalAlignmentChecker.cs`（合并入 SemanticJudge 的 goal_adherence 维度）
- **删除**：ChapterDraftJob 中的多层重试逻辑（由 Pipeline 的 Repair Step 替代）

#### S3 验证清单

1. SemanticJudge 单元测试（Mock LLM 返回各种评分组合）
2. TargetedRepair 集成测试：构造一个第 3 段违规的草稿 → 只修复第 3 段
3. SummaryGround 测试：构造偏离的摘要 → 校正后一致
4. 端到端：生成一个纯日常章节 → Judge 通过；生成一个故意越界的 → AwaitingReview
5. `DraftVerifierTests` 迁移为 `SemanticJudgeTests`

---

### S4: 基础设施 + 可靠性

> 目标：解决基础设施缺陷和代码维护性问题。
> 依赖：S2（Pipeline 已就位，基于新架构修复）

#### S4-1: LLM Provider 生命周期修复

- **新增文件**：`Infrastructure/Llm/LlmContextAccessor.cs`（AsyncLocal 存储）
- **新增文件**：`Infrastructure/Llm/LlmPreferenceJobFilter.cs`（Hangfire IServerFilter）
- **改动**：所有 Job 移除手动 `ApplyUserLlmPreferenceAsync()` 调用

#### S4-2: Prompt 模板缓存

- **改动**：`FileSystemPromptTemplateProvider` 包装为 `CachedPromptTemplateProvider`
- 使用 `IMemoryCache`，过期时间可配置（开发 1 分钟 / 生产 10 分钟）

#### S4-3: Feature Flag 补齐

- StyleConsistencyCheckJob 新增 Feature Flag
- ChapterAutoPlanJob 新增 Feature Flag

#### S4-4: BatchDraftRecoveryService 调优

- `MaxRecoveryCount` 从 2 提高至 5
- 新增 `LeaseDuration` 配置化（通过 `IConfiguration`）

#### S4-5: 角色名模糊匹配

- **改动**：ChapterEventExtractionJob / CanonFactExtractionJob 中的角色名解析
- 从精确匹配改为：先精确 → 再去姓/去名 → 再包含匹配
- 匹配失败时记录警告日志（而非静默丢弃）

#### S4 验证清单

1. Hangfire Job 测试：无手动 LLM 偏好设置 → 仍正确读取用户偏好
2. Prompt 缓存测试：修改模板文件 → 过期后读取到新版
3. Feature Flag 测试：关闭 StyleConsistency → 后处理跳过
4. 角色名匹配测试："小明" → 匹配到 "林小明"

---

## 4. 文件变更总览

### 新增文件

| 路径 | 层 | 说明 |
|------|---|------|
| `Application/Abstractions/Draft/ChapterContract.cs` | Application | 章节契约值对象 |
| `Application/Abstractions/Draft/IContractBuilder.cs` | Application | 契约构建器接口 |
| `Application/Abstractions/Draft/IDraftPipelineStep.cs` | Application | 管道步骤接口 |
| `Application/Abstractions/Draft/DraftPipelineContext.cs` | Application | 管道上下文 |
| `Application/Abstractions/Draft/DraftState.cs` | Application | 状态枚举 + 转换规则 |
| `Application/Abstractions/Draft/TokenBudget.cs` | Application | Token 预算管理器 |
| `Application/Abstractions/Draft/BudgetPriority.cs` | Application | 预算优先级枚举 |
| `Application/Abstractions/Draft/TokenAllocationPlan.cs` | Application | 预算分配结果 |
| `Application/Abstractions/Draft/ValidationVerdict.cs` | Application | 验证结果 |
| `Application/Abstractions/Draft/JudgeDimension.cs` | Application | 验证维度定义 |
| `Application/Abstractions/Llm/ITokenCounter.cs` | Application | Token 计数器接口 |
| `Infrastructure/Draft/DraftPipeline.cs` | Infrastructure | 管道执行器 |
| `Infrastructure/Draft/ContractBuilder.cs` | Infrastructure | 契约构建器实现 |
| `Infrastructure/Draft/SemanticJudge.cs` | Infrastructure | LLM-as-Judge 验证 |
| `Infrastructure/Draft/Steps/ContractBuildStep.cs` | Infrastructure | Step 10 |
| `Infrastructure/Draft/Steps/TokenBudgetStep.cs` | Infrastructure | Step 20 |
| `Infrastructure/Draft/Steps/CharacterContextStep.cs` | Infrastructure | Step 30 |
| `Infrastructure/Draft/Steps/TimelineContextStep.cs` | Infrastructure | Step 31 |
| `Infrastructure/Draft/Steps/WorldRuleContextStep.cs` | Infrastructure | Step 32 |
| `Infrastructure/Draft/Steps/ContinuityContextStep.cs` | Infrastructure | Step 33 |
| `Infrastructure/Draft/Steps/FactContextStep.cs` | Infrastructure | Step 34 |
| `Infrastructure/Draft/Steps/NovelContextStep.cs` | Infrastructure | Step 35 |
| `Infrastructure/Draft/Steps/PromptCompileStep.cs` | Infrastructure | Step 40 |
| `Infrastructure/Draft/Steps/LlmGenerateStep.cs` | Infrastructure | Step 50 |
| `Infrastructure/Draft/Steps/StructuralValidateStep.cs` | Infrastructure | Step 60 |
| `Infrastructure/Draft/Steps/SemanticJudgeStep.cs` | Infrastructure | Step 70 |
| `Infrastructure/Draft/Steps/TargetedRepairStep.cs` | Infrastructure | Step 75 |
| `Infrastructure/Draft/Steps/SummaryGroundStep.cs` | Infrastructure | Step 80 |
| `Infrastructure/Draft/Steps/CommitStep.cs` | Infrastructure | Step 90 |
| `Infrastructure/Llm/SharpTokenCounter.cs` | Infrastructure | Token 计数实现 |
| `Infrastructure/Llm/LlmContextAccessor.cs` | Infrastructure | AsyncLocal LLM 上下文 |
| `Infrastructure/Llm/LlmPreferenceJobFilter.cs` | Infrastructure | Hangfire Job Filter |
| `Infrastructure/Draft/DraftSummaryGrounder.cs` | Infrastructure | 摘要事实性校验 |

### 修改文件

| 路径 | 改动 |
|------|------|
| `Domain/Enums/ChapterStatus.cs` | 新增 `AwaitingReview` 枚举值 |
| `Domain/Entities/Chapter.cs` | 新增 `ContractSnapshot` 字段 |
| `Infrastructure/Jobs/ChapterDraftJob.cs` | 重写为调用 DraftPipeline（~320行→~50行） |
| `Infrastructure/Jobs/BatchChapterDraftJob.cs` | 后处理改为 Saga 模式 |
| `Infrastructure/Jobs/ChapterDraftRevisionJob.cs` | 适配新 Pipeline（小改） |
| `Infrastructure/Persistence/MuseSpaceDbContext.cs` | 配置 ContractSnapshot 列 |
| `Infrastructure/DI/ServiceCollectionExtensions.cs` | 注册新服务 |
| `prompts/drafting/scene-v1.md` | 移除 FutureBeats 段落 |

### 删除文件

| 路径 | 替代 |
|------|------|
| `Infrastructure/Story/StoryContextBuilder.cs` | 拆分为 6 个 ContextStep |
| `Infrastructure/Jobs/Internal/ChapterDraftScopeBuilder.cs` | 合并入 ContractBuilder |
| `Infrastructure/Jobs/Internal/ChapterDraftScope.cs` | 替换为 ChapterContract |
| `Infrastructure/Jobs/Internal/DraftVerifier.cs` | 替换为 SemanticJudge |
| `Infrastructure/Jobs/Internal/SceneGoalAlignmentChecker.cs` | 合并入 SemanticJudge |

### 测试迁移

| 旧测试 | 新测试 |
|--------|--------|
| `StoryContextBuilderTests` | 各 ContextStep 独立测试 |
| `ChapterDraftScopeBuilderTests` | `ContractBuilderTests` |
| `DraftVerifierTests` | `SemanticJudgeTests` + `StructuralValidateStepTests` |

---

## 5. 新增依赖

| 包 | 版本 | 许可 | 安装位置 |
|----|------|------|---------|
| SharpToken | latest stable | MIT | MuseSpace.Infrastructure |

无其他新增包依赖。

---

## 6. 数据库迁移

单次迁移，包含：
- `chapters` 表新增 `contract_snapshot` 列（text, nullable）
- `ChapterStatus` 枚举新增 `AwaitingReview` 值

迁移命令：
```bash
cd muse-space
dotnet ef migrations add RE_AddContractSnapshotAndReviewStatus \
  --project src/MuseSpace.Infrastructure \
  --startup-project src/MuseSpace.Api \
  --output-dir Migrations
dotnet ef database update \
  --project src/MuseSpace.Infrastructure \
  --startup-project src/MuseSpace.Api
```

---

## 7. 前端适配（最小化）

仅需处理新的 `AwaitingReview` 状态：
- 章节列表中显示橙色标记
- 提供"重新生成"操作按钮
- 任务面板中显示验证失败原因

API 接口无变化。

---

## 8. 实施依赖关系图

```
S0（止血）
 │
 ▼
S1（契约化 + Token 预算）
 │
 ├──────────────────┐
 ▼                  ▼
S2（Pipeline +      S4（基础设施）← 可与 S2 并行
   Context Providers）
 │
 ▼
S3（智能验证 + 定向修复）
```

S0 → S1 → S2 → S3 是串行主线。
S4 可与 S2 并行执行（独立改动）。

---

## 9. 风险与缓解

| 风险 | 缓解措施 |
|------|---------|
| SemanticJudge 额外 LLM 调用增加成本 | Judge 只在生成后调用一次；段落修复最多 2 次。单章总计最多 4 次 LLM 调用（生成 1 + Judge 1 + 修复 1 + 再 Judge 1），与现有的 3 层重试相当 |
| 直接替换策略的回归风险 | S0 阶段不改架构只做止血；S1-S3 每个阶段都有独立验证清单；全程保持 `dotnet build` 通过 |
| SharpToken tokenizer 与实际模型不一致 | SharpToken 支持 GPT/Claude/DeepSeek 主流模型；偏差在 5% 以内，对预算分配足够精确 |
| ContractBuilder 校验过于严格导致正常章节无法生成 | SceneGoal 非空是唯一硬性要求；角色列表为空时自动从大纲推断，不阻断 |
