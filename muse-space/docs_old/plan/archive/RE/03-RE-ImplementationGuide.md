# RE 实现指南 — AI 修改约束文档

> **目标读者：** 任何未来修改草稿生成（ChapterDraftJob、Pipeline Steps、SemanticJudge 等）相关代码的 AI。
>
> **阅读要求：** 修改本 Pipeline 任何部分前，必须通读 §1（核心不变量）和 §3（数据流契约）。
>
> **代号：** RE（Refactor Engine）— 已于 2026-05-25 完整实现并通过端到端验证。

---

## §1 核心不变量 ❌ 禁止破坏

以下约束是 RE 重构解决历史问题的核心设计决策，任何修改若破坏这些约束，将导致原有 P0 级问题复现。

---

### 1.1 IDraftPipelineStep 必须由 Scrutor 自动扫描注册

```csharp
// ✅ 正确：ServiceCollectionExtensions.cs 中现有写法
services.Scan(scan => scan
    .FromAssemblyOf<ContractBuildStep>()
    .AddClasses(c => c.AssignableTo<IDraftPipelineStep>())
    .AsImplementedInterfaces()
    .WithScopedLifetime());

// ❌ 禁止：不要再手动注册任何 Step
services.AddScoped<IDraftPipelineStep, SomeNewStep>(); // 会导致双重注册
```

**破坏后果：** Scrutor 已注册一次，手动再注册 = 同一 Step 被执行两次，或生命周期不匹配导致 DbContext 被跨请求复用。

---

### 1.2 Step Order 号不可随意调整

以下 Order 序列是业务约束，不是随意编号：

| Order | Step | 为什么不能移动 |
|-------|------|----------------|
| 10 | ContractBuildStep | 必须最先；所有后续 Step 依赖 `context.Contract` |
| 20 | TokenBudgetStep | 依赖 Contract；ContextSteps(30-35) 依赖 Budget |
| 30-35 | *ContextStep × 6 | 依赖 Contract + Budget；PromptCompile(40) 依赖全部 |
| 40 | PromptCompileStep | 依赖所有 Context 字段；LlmGenerate(50) 依赖渲染结果 |
| 50 | LlmGenerateStep | 依赖 Prompt；Validate(60/70) 依赖 DraftText |
| 60 | StructuralValidateStep | 零成本校验必须在昂贵的 SemanticJudge(70) 前 |
| 70 | SemanticJudgeStep | 依赖 DraftText；TargetedRepair(75) 依赖 Verdict |
| 75 | TargetedRepairStep | 修复后需重新 Judge；Order 必须在 70 之后 |
| **80** | **SummaryGroundStep** | **必须在 Commit(90) 之前**；摘要校正后才能持久化 |
| **90** | **CommitStep** | **必须最后**；唯一写库入口 |

```
// ❌ 严重禁止：将 CommitStep 提前到 SummaryGroundStep 之前
// 后果：未校正的 DraftSummary 被持久化 → 后续章节衔接使用错误摘要 → P0-3 复现
```

---

### 1.3 验证失败时必须清空 DraftText

```csharp
// ✅ 正确：ChapterDraftJob.cs 中对 TerminalFailure 的处理
if (result.IsTerminalFailure)
{
    chapter.DraftText = null;           // ← 必须清空
    chapter.Status = ChapterStatus.AwaitingReview;
    await _chapterRepo.SaveAsync(projectId, chapter);
}

// ❌ 禁止：验证失败时保留 DraftText（无论内容是否看起来"还行"）
// 后果：错误草稿的 DraftSummary 被后续章节的 ContinuityContextStep 加载 → P0-2 复现
```

---

### 1.4 CommitStep 只读 context.DraftSummary，禁止在其中调用 DraftSummaryGrounder

```csharp
// ✅ 正确：CommitStep(90) 中
chapter.DraftSummary = context.DraftSummary; // 直接读，已被 SummaryGroundStep(80) 校正过

// ❌ 禁止：在 CommitStep 里再次调用 _summaryGrounder.GroundAsync()
// 后果：二次覆盖校正结果，且消耗额外 LLM 调用（这个 bug 在 RE 中已修复）
```

---

### 1.5 Prompt 中永远不注入 FutureBeats

```csharp
// ✅ 正确：SceneDraftSkill.cs 中（旧 Skill 路径）
["reserved_future_beats"] = string.Empty, // RE S0-1: 不注入，仅供验证器使用

// ✅ 正确：PromptCompileStep 中的 EnsureDefaults 方法
vars.TryAdd("reserved_future_beats", string.Empty); // 保证模板变量存在但为空

// ❌ 禁止：将任何形式的"后续章节节拍/计划"注入生成 Prompt
// 后果：LLM 提前"看见"未来内容 → 生成当前章节时越界写出后续情节 → P0-1 复现
```

---

### 1.6 所有 Step 的 ShouldExecute 必须无副作用

```csharp
// ✅ 正确：只读 context，决定是否激活
public bool ShouldExecute(DraftPipelineContext context)
    => context.Contract?.Mode != GenerationMode.Original;

// ❌ 禁止：在 ShouldExecute 中查数据库、发网络请求、修改 context
// 原因：Pipeline 在执行前会调用 ShouldExecute 做跳过判断，副作用会在意外时机触发
```

---

### 1.7 DraftPipeline 异常不向外抛出（Step 级异常）

```csharp
// DraftPipeline.cs 的异常处理策略（不可修改）：
// - OperationCanceledException → 重新抛出（让 Hangfire 取消机制正常工作）
// - 其他 Exception → 记录 LogError，设 State=Failed，返回 context（不抛出）
// ❌ 禁止：在 Step 中将异常 swallow（catch 后不设 ShouldAbort），会导致管道静默失效
```

---

## §2 文件职责速查表

修改任何文件前，先看此表确认职责边界。

### Application 层（`src/MuseSpace.Application/`）

| 文件 | 职责 | 关键注意 |
|------|------|---------|
| `Drafting/Pipeline/IDraftPipelineStep.cs` | Pipeline Step 接口定义 | `ShouldExecute` 有默认实现 `=> true`；`ExecuteAsync` 返回 `bool`（true=继续，false=中止） |
| `Drafting/Pipeline/DraftPipelineContext.cs` | Pipeline 全程共享状态 | 新增字段时注意生命周期（Scoped per Job）；`Options` 字段传入原始请求参数 |
| `Drafting/Pipeline/DraftState.cs` | Pipeline 状态枚举 | `Completed`/`Failed`/`Repairing` 是三个关键终态 |
| `Drafting/Pipeline/ChapterContract.cs` | 章节生成契约值对象 | `[JsonIgnore]` 字段不会被序列化到 ContractSnapshot；`FutureSignatures` 是验证专用不注入 Prompt |
| `Drafting/Pipeline/TokenBudget.cs` | Token 分层预算管理器 | P0=必须包含；P1=关键；P2=重要；P3=补充；P4=可选 |
| `Drafting/Pipeline/ValidationVerdict.cs` | SemanticJudge 评分结果 | `Passed`=true 时 overall≥0.7；`RepairInstruction` 供 TargetedRepair 使用 |
| `Abstractions/Llm/ITokenCounter.cs` | Token 计数接口 | 实现：`SharpTokenCounter`（cl100k_base 编码） |

### Infrastructure 层 — Steps（`src/MuseSpace.Infrastructure/Drafting/Steps/`）

| 文件 | Order | 关键约束 |
|------|-------|---------|
| `ContractBuildStep.cs` | 10 | Chapter/Outline 不存在时 `ShouldAbort=true`；持久化 ContractSnapshot 不在此处（在 CommitStep） |
| `TokenBudgetStep.cs` | 20 | 从 `ILlmProviderSelector` 获取 ModelMaxTokens；Budget 写入 `context.Budget` |
| `CharacterContextStep.cs` | 30 | 仅加载 Contract.MustAppear + MayAppear 的角色；`MustNotAppear` 角色不加载 |
| `TimelineContextStep.cs` | 31 | 只加载当前章节**之前**的事件；不加载 FutureEvents |
| `WorldRuleContextStep.cs` | 32 | 按 `Contract.MaxRevealLevel` 过滤规则；高揭示等级才加载高密度世界规则 |
| `ContinuityContextStep.cs` | 33 | 加载上一章的 `DraftSummary`（已校正的）作为衔接锚点；这是防止章节断层的关键 |
| `FactContextStep.cs` | 34 | 正典事实(Canon) + 软状态；软状态按相关角色过滤 |
| `NovelContextStep.cs` | 35 | 仅在 `contract.Mode != Original` 且 `SourceNovelId != null` 时激活；做语义向量检索 |
| `PromptCompileStep.cs` | 40 | `EnsureDefaults` 方法保证所有 `{{变量}}` 都有值（空字符串兜底）；禁止删除此方法 |
| `LlmGenerateStep.cs` | 50 | 解析 JSON `{scene_text, summary}`；解析失败时返回原文作为 DraftText |
| `StructuralValidateStep.cs` | 60 | 零 LLM 成本；字数<1500/格式异常/禁止角色出现 → `ShouldAbort=true` |
| `SemanticJudgeStep.cs` | 70 | 0.7=通过阈值；0.4-0.7=触发修复；<0.4=直接拒绝 |
| `TargetedRepairStep.cs` | 75 | `context.MaxRepairRounds`（默认 2）用尽后 `ShouldAbort=true`；修复后会**重新调用 SemanticJudge** |
| `SummaryGroundStep.cs` | 80 | 调用 `DraftSummaryGrounder`；校正结果写回 `context.DraftSummary`；CommitStep 依赖此步 |
| `CommitStep.cs` | 90 | **唯一写库入口**；`chapter.DraftText`/`DraftSummary`/`ContractSnapshot`/`Status` |

### Infrastructure 层 — 核心组件（`src/MuseSpace.Infrastructure/Drafting/`）

| 文件 | 职责 | 关键注意 |
|------|------|---------|
| `DraftPipeline.cs` | 步骤执行器 | Step 级异常不向外抛出（见 §1.7）；`LogDebug` 记录每步开始/完成 |
| `ContractBuilder.cs` | 契约构建器（静态类） | `InferRevealLevel` / `BuildPlanText` 静态方法仍被 `ChapterDraftScopeBuilder`（旧路径）调用 |
| `SemanticJudge.cs` | LLM-as-Judge 多维度评分 | 5 个维度：goal_adherence / character_fidelity / temporal_boundary / continuity / reveal_compliance |
| `../Jobs/Internal/DraftSummaryGrounder.cs` | 摘要事实性校验 | 已手动注册 `services.AddScoped<DraftSummaryGrounder>()`（Scrutor 不扫描非接口注册类）⚠️ |

### Infrastructure 层 — 基础设施

| 文件 | 职责 | 关键注意 |
|------|------|---------|
| `Llm/SharpTokenCounter.cs` | Token 计数（cl100k_base 编码） | Singleton 生命周期；编码器初始化成本高 |
| `Llm/LlmContextAccessor.cs` | AsyncLocal 存储 LLM 偏好 | Hangfire Job 切换线程时通过 `LlmPreferenceJobFilter` 清理 |
| `Llm/LlmPreferenceJobFilter.cs` | Hangfire IServerFilter | OnPerforming/OnPerformed 时清理 AsyncLocal，防止 Job 间污染 |
| `Prompt/CachedPromptTemplateProvider.cs` | Prompt 模板 IMemoryCache 缓存 | 默认 5 分钟过期；修改模板文件后需等缓存过期或重启 |
| `Helpers/CharacterNameMatcher.cs` | 角色名模糊匹配（静态工具类） | 4 级匹配：精确→去姓→去名→包含；已接入 ChapterEventExtractionJob 和 CanonFactExtractionJob |

### 修改过的关键文件

| 文件 | 修改内容 | 注意 |
|------|---------|------|
| `src/MuseSpace.Infrastructure/Jobs/ChapterDraftJob.cs` | 重写为调用 `DraftPipeline`（320行→194行） | 三种结果处理：Completed / TerminalFailure / Abort（见 §1.3） |
| `src/MuseSpace.Domain/Entities/Chapter.cs` | 新增 `ContractSnapshot` 字段 | 对应 DB 列 `contract_snapshot`（text, nullable）；迁移：`20260525040434_AddChapterContractSnapshot` |
| `src/MuseSpace.Domain/Enums/ChapterStatus.cs` | 新增 `AwaitingReview` / `PartiallyProcessed` | `AwaitingReview` = DraftText 为 null；`PartiallyProcessed` = DraftText 有效但后处理失败 |
| `src/MuseSpace.Api/Extensions/ServiceCollectionExtensions.cs` | Pipeline DI 注册块 | Scrutor 扫描 + 手动 `AddScoped<DraftSummaryGrounder>()` |
| `prompts/drafting/scene-v1.md` | 移除 `{{reserved_future_beats}}` 注入 | 变量仍存在于 EnsureDefaults 但值永远为空字符串 |

---

## §3 步骤间数据流契约

> Context 字段的读写关系。新增/修改 Step 前必须检查依赖链是否完整。

| Step (Order) | 读取 Context 字段 | 写入 Context 字段 |
|---|---|---|
| ContractBuildStep (10) | `ChapterId`, `OutlineId`, `Options` | `Contract`, `State=BuildingContext` |
| TokenBudgetStep (20) | `Contract` | `Budget` |
| CharacterContextStep (30) | `Contract`, `OutlineId` | `Characters` |
| TimelineContextStep (31) | `Contract`, `ProjectId` | `Timeline` |
| WorldRuleContextStep (32) | `Contract`, `ProjectId` | `WorldRules` |
| ContinuityContextStep (33) | `Contract`, `ChapterId`, `ProjectId` | `Continuity`（含上章 DraftSummary 锚点） |
| FactContextStep (34) | `Contract`, `ProjectId` | `Facts` |
| NovelContextStep (35) | `Contract`, `Options` | `Novel` |
| PromptCompileStep (40) | `Contract`, `Budget`, `Characters`, `Timeline`, `WorldRules`, `Continuity`, `Facts`, `Novel`, `Options` | `RenderedSystemPrompt`, `RenderedUserPrompt` |
| LlmGenerateStep (50) | `RenderedSystemPrompt`, `RenderedUserPrompt` | `DraftText`, `DraftSummary`（未校正）, `State=Validating` |
| StructuralValidateStep (60) | `DraftText`, `Contract` | `ShouldAbort`（条件） |
| SemanticJudgeStep (70) | `DraftText`, `Contract`, `RepairRounds`, `MaxRepairRounds` | `ValidationIssues`, `State`（Repairing 或 Failed）, `ShouldAbort`（条件） |
| TargetedRepairStep (75) | `DraftText`, `Contract`, `ValidationIssues`, `RepairRounds` | `DraftText`（修复后），`RepairRounds++`，重新写 `State`；`ShouldAbort`（修复用尽时） |
| SummaryGroundStep (80) | `DraftText`, `DraftSummary` | `DraftSummary`（校正后覆盖） |
| CommitStep (90) | `DraftText`, `DraftSummary`, `Contract` | **写库**：`Chapter.DraftText`, `Chapter.DraftSummary`, `Chapter.ContractSnapshot`, `Chapter.Status` |

**关键依赖链：**
```
ContractBuild(10) → [所有 Context Steps] → PromptCompile(40) → LlmGenerate(50)
                                                                      ↓
SummaryGround(80) ← TargetedRepair(75) ← SemanticJudge(70) ← StructuralValidate(60)
       ↓
  Commit(90)
```

---

## §4 扩展规范

### 新增 Pipeline Step（3 步）

**Step 1：** 创建文件 `src/MuseSpace.Infrastructure/Drafting/Steps/{功能名}Step.cs`

```csharp
using MuseSpace.Application.Drafting.Pipeline;
using Microsoft.Extensions.Logging;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>RE S?-?: 说明此 Step 解决什么问题</summary>
public sealed class MyNewStep : IDraftPipelineStep
{
    public string Name => "MyNew";
    public int Order => 45; // 选择合适的 Order 号（不与现有冲突）

    private readonly ILogger<MyNewStep> _logger;
    // 注入其他依赖（Scoped 生命周期）

    public MyNewStep(ILogger<MyNewStep> logger)
    {
        _logger = logger;
    }

    // 可选：条件激活（默认 true）
    public bool ShouldExecute(DraftPipelineContext context)
        => context.Contract?.SomeCondition == true;

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        // 返回 true → 继续；返回 false → 中止 Pipeline
        // 设 context.ShouldAbort = true + context.State = DraftState.Failed → 同效果
        return true;
    }
}
```

**Step 2：** 无需修改 DI 注册。Scrutor 会自动发现并以 Scoped 生命周期注册。

**Step 3：** 在 §3 数据流契约表中补充新 Step 的读写字段（更新本文档）。

---

### Order 号选择原则

- **< 10** — 预留（不使用）
- **11-19** — ContractBuild 的后处理（如 Contract 增强）
- **21-29** — TokenBudget 的后处理
- **36-39** — 新的 ContextProvider（读 Contract，写 Context 字段）
- **41-49** — PromptCompile 的后处理（如 Prompt 增强/裁剪）
- **51-59** — LlmGenerate 的后处理（如原始输出清洗）
- **61-69** — 额外的结构校验
- **71-74** — SemanticJudge 的后处理（不要在此范围内放 TargetedRepair，它是 75）
- **76-79** — TargetedRepair 的后处理
- **81-89** — 额外的持久化前处理
- **> 90** — 不使用（Commit 必须最后）

---

### 修改现有 Step 的约束

1. **不要改变 Step 的 `Order` 值**（会破坏上下游依赖链）
2. **新增依赖注入参数**：通过构造函数注入，不破坏接口
3. **修改 `ShouldExecute` 逻辑**：必须保证无副作用（只读 context）
4. **修改 Context 写入字段**：同步更新 §3 数据流契约表

---

## §5 已修复的坑点记录

> 历史上犯过的错误，防止被重新引入。

### 坑 1：DraftSummaryGrounder 未被 Scrutor 扫描

**现象：** 应用启动报 `Unable to resolve service for type 'DraftSummaryGrounder'`

**根因：** Scrutor 扫描 `IDraftPipelineStep` 时只注册实现了**接口**的类。`DraftSummaryGrounder` 没有接口，是直接注入的具体类，Scrutor 不会处理它。

**修复位置：** `src/MuseSpace.Api/Extensions/ServiceCollectionExtensions.cs`
```csharp
// Pipeline DI 块中手动补充：
services.AddScoped<DraftSummaryGrounder>();
```

**防止复现：** 任何不实现接口但被 Pipeline 直接依赖的类，都必须手动注册。

---

### 坑 2：CommitStep 重复调用 DraftSummaryGrounder

**现象：** DraftSummary 在 SummaryGroundStep(80) 校正后，CommitStep(90) 又再次覆盖校正结果

**根因：** CommitStep 原来也调用了 `_summaryGrounder.GroundAsync()`，在 SummaryGroundStep 存在之前这是必要的，但重构后成了重复调用。

**修复位置：** `src/MuseSpace.Infrastructure/Drafting/Steps/CommitStep.cs`
```csharp
// ✅ 现在的写法（直接读，不再调用 grounder）
chapter.DraftSummary = context.DraftSummary; // 已由 SummaryGroundStep(80) 校正
```

**防止复现：** 数据写库前的最后转换只能在 SummaryGroundStep(80) 中发生，CommitStep(90) 只做读取+持久化。

---

### 坑 3：ContractSnapshot 列迁移未应用

**现象：** 应用启动无报错，但 `GET /chapters` 返回 500，日志中出现 `column c.ContractSnapshot does not exist`

**根因：** `Chapter.ContractSnapshot` 属性和 `20260525040434_AddChapterContractSnapshot` 迁移文件已创建，但未执行 `dotnet ef database update`，数据库列不存在。

**修复命令：**
```bash
cd muse-space
dotnet ef database update \
  --project src/MuseSpace.Infrastructure \
  --startup-project src/MuseSpace.Api
```

**防止复现：** 新增实体属性后，必须先 apply migration 再启动应用。如果已有迁移文件但未 apply，`dotnet ef migrations list` 会显示该迁移处于 `(Pending)` 状态。

---

## §6 旧代码现状说明

> 以下文件仍存在但已被 Pipeline 替代，修改时不要误将逻辑写回这些文件。

| 文件 | 状态 | 说明 |
|------|------|------|
| `Infrastructure/Story/StoryContextBuilder.cs` | 保留，**仍在使用** | 被 `SceneDraftSkill` / `DraftRevisionSkill` 调用（旧 Skill 路径）；**不要删除** |
| `Infrastructure/Jobs/Internal/ChapterDraftScopeBuilder.cs` | 保留，**部分使用** | `InferRevealLevel` / `BuildPlanText` 静态方法被 `ContractBuilder` 调用；主体方法 `Build()` 已废弃 |
| `Infrastructure/Jobs/Internal/ChapterDraftScope.cs` | 保留，仅旧测试引用 | 已被 `ChapterContract` 替代；旧测试 `DraftVerifierTests` / `ChapterDraftScopeBuilderTests` 仍依赖 |
| `Infrastructure/Jobs/Internal/DraftVerifier.cs` | `[Obsolete]` 标记 | 已被 `StructuralValidateStep` + `SemanticJudgeStep` 替代 |
| `Infrastructure/Jobs/Internal/SceneGoalAlignmentChecker.cs` | `[Obsolete]` 标记 | 已被 `SemanticJudge` 的 `goal_adherence` 维度替代 |

**关键原则：** 新增草稿生成相关功能时，**只修改 Pipeline Steps 或 DraftPipeline**，不要修改旧 Skill 路径（`SceneDraftSkill` / `StoryContextBuilder`）中的逻辑。两套路径并行存在，互不干扰。
