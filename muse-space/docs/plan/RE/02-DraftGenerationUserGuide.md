# 草稿生成功能使用指南（RE 重构后）

> 适用版本：RE 重构完成后（含 Pipeline 管道、SemanticJudge 验证、ContractBuilder 契约化）

---

## 1. 核心变化概述

RE 重构后，草稿生成由**单体大 Prompt + 关键词校验**改为**分阶段 Pipeline + LLM-as-Judge 语义验证**。对用户而言最直观的变化：

| 行为 | 重构前 | 重构后 |
|------|--------|--------|
| 生成时间 | 约 30-60s | 约 60-120s（含验证 + 可能的自动修复） |
| 验证不通过 | 仍保存草稿（可能错误） | **不保存草稿**，章节进入 `AwaitingReview` 状态 |
| 摘要准确性 | 直接信任 LLM 自我总结 | 自动与草稿正文做一致性校正 |
| 后续章节连贯性 | 依赖前一章 LLM 摘要 | 摘要经过校正后才写入，传播链更可靠 |
| 角色信息 | 从大纲全部角色中筛选 | 基于 Contract 精确匹配，只注入本章出场角色 |
| Future Beats 泄漏 | 后续章节节拍可能注入 Prompt | 物理移除，LLM 不再"看见"未来内容 |

---

## 2. 前置条件

在触发草稿生成之前，章节必须具备以下**最少字段**：

| 字段 | 重要性 | 说明 |
|------|--------|------|
| `Goal`（场景目标） | **必须** | ContractBuilder 会校验不为空；空则直接中止 |
| `Number`（章节编号） | 必须 | 用于确定衔接锚点和时间线上下文 |
| `StoryOutlineId` | 必须 | 用于加载角色、世界规则等上下文 |
| `Conflict`（冲突） | 推荐 | 提升 SemanticJudge goal_adherence 评分 |
| `EmotionCurve`（情绪弧） | 推荐 | 影响生成质量 |
| `KeyCharacterIds`（关键角色） | 推荐 | 指定本章必须出场的角色 |
| `MustIncludePoints`（必含节拍） | 推荐 | Pipeline 中作为 Contract 的 MustHitBeats |

> **提示：** 如果以上字段不完整，可先调用 `POST /auto-plan` 让系统自动填充，再生成草稿。

---

## 3. 章节状态机

```
Planned
  │
  ▼（触发 generate-draft）
Drafting          ← Pipeline 成功完成
  │
  ├─→ AwaitingReview   ← 验证失败 / 修复 2 次仍未通过（DraftText 为空）
  │
  ├─→ PartiallyProcessed ← 草稿有效，但后处理失败（事件/事实提取出错）
  │
  ▼（调用 adopt-draft）
Finalized
```

| 状态 | 含义 | DraftText | 下一步操作 |
|------|------|-----------|-----------|
| `Planned` | 未生成 | 空 | 触发生成 |
| `Drafting` | 草稿生成成功 | 有内容 | 查看 / 修改 / 采用 |
| `Revising` | 正在修改草稿 | 有内容 | 等待修改完成 |
| `AwaitingReview` | 验证失败待审查 | **空** | 检查章节规划后重新生成 |
| `PartiallyProcessed` | 草稿有效但后处理失败 | 有内容 | 草稿可正常使用；后处理可手动重跑 |
| `Finalized` | 已定稿 | 有内容 | 定稿内容已固化 |

---

## 4. API 使用说明

### 4.1 单章草稿生成

**端点：** `POST /api/projects/{projectId}/chapters/{chapterId}/generate-draft`

**请求体（全部为可选字段）：**

```json
{
  // === 原著续写相关（Module E）===
  "generationMode": "Original",             // Original | ContinueFromOriginal | SideStoryFromOriginal | ExpandOrRewrite
  "sourceNovelId": null,                    // 原著 ID（续写/衍生模式必填）
  "continuationStartChapterNumber": null,   // 从第几章开始续写（null = 从最后一章续）
  "divergencePolicy": "SoftCanon",          // StrictCanon | SoftCanon | AlternateTimeline

  // === 局部参考（Module B）===
  "referenceText": null,                    // 参考片段原文
  "referenceFocus": null,                   // 重点参考的方面（文风/结构/对话等）
  "referenceStrength": null,                // 参考强度（轻度/中度/重度）

  // === 原著语义检索 ===
  "includeNovelContext": false,             // 是否启用原著语义相似段落检索

  // === 衍生模式补充 ===
  "relatedCharacterIds": [],               // 衍生相关角色 ID 列表
  "branchTopic": null                       // 衍生主题描述
}
```

**最简调用（纯原创模式）：**
```json
{}
```

**响应（立即返回，任务异步执行）：**
```json
{
  "success": true,
  "data": "已提交章节草稿生成任务"
}
```

> ⚠️ 生成是异步的，响应 200 只代表任务入队成功，不代表草稿已生成。请轮询章节状态。

---

### 4.2 查询章节状态

**端点：** `GET /api/projects/{projectId}/chapters/{chapterId}`

**响应中关注字段：**
```json
{
  "success": true,
  "data": {
    "id": "...",
    "title": "...",
    "status": "Drafting",     // 关注此字段
    "draftText": "...",       // Drafting/PartiallyProcessed 时有内容
    "draftSummary": "..."
  }
}
```

**轮询建议（前端实现参考）：**
- 提交生成后每 5 秒轮询一次
- 当 `status` 变为 `Drafting` / `AwaitingReview` / `PartiallyProcessed` 时停止轮询
- 超过 3 分钟未变化可视为异常

---

### 4.3 草稿修改

适用于对已有草稿（`Drafting` 或 `PartiallyProcessed` 状态）进行局部修改。

**端点：** `POST /api/projects/{projectId}/chapters/{chapterId}/revise-draft`

```json
{
  "instruction": "将第三段告别场景展开为完整描写，加入更多内心独白",  // 必填
  "selectedPassage": "那一刻他转身离去..."   // 可选：用户选中的段落，Agent 会优先处理
}
```

---

### 4.4 采用草稿为定稿

**端点：** `POST /api/projects/{projectId}/chapters/{chapterId}/adopt-draft`

```json
{
  "overrideExisting": false   // true = 覆盖已有定稿；false（默认）= 定稿已存在时返回 409
}
```

**409 Conflict 场景处理：**
```json
// 409 响应体
{
  "success": false,
  "errorMessage": "EXISTING_FINAL_CONFLICT",
  "data": {
    "adopted": false,
    "finalLength": 3200,    // 已有定稿字数
    "draftLength": 4100     // 当前草稿字数
  }
}
```
前端应在此处弹出二次确认框，用户确认后以 `overrideExisting: true` 重新请求。

---

### 4.5 批量草稿生成

**端点：** `POST /api/projects/{projectId}/chapters/batch-generate-draft`

```json
{
  "storyOutlineId": "...",       // 目标大纲 ID（null = 使用默认大纲）
  "fromNumber": 1,               // 起始章节编号（含）
  "toNumber": 5,                 // 结束章节编号（含）
  "skipChaptersWithDraft": true, // true = 跳过已有草稿的章节
  "autoFillPlan": true           // true = 生成前自动补全缺失规划字段
}
```

**限制：**
- 每次批量最多 10 章（`HardMaxBatchSize`）
- 同一大纲同时只能运行一个批量任务（返回 409 表示已有进行中的批量）

**查询批量进度：**
```
GET /api/projects/{projectId}/chapter-batch-runs/{runId}
```

**取消批量任务（当前章节完成后停止）：**
```
POST /api/projects/{projectId}/chapter-batch-runs/{runId}/cancel
```

---

## 5. AwaitingReview 状态处理

当章节进入 `AwaitingReview`，表示生成管道中的语义验证**连续 2 次修复后仍未通过**，或初始评分低于 0.4（严重偏离）。

### 5.1 诊断步骤

1. **查看 Hangfire Dashboard** (`/hangfire`) → 找到对应 `ChapterDraftJob` → 查看日志中的 `Pipeline` 完整输出

2. **常见原因及解决：**

| 现象 | 原因 | 解决方式 |
|------|------|---------|
| `goal_adherence` 评分低 | `Goal` 字段描述太模糊或与本章内容不符 | 重写 `Goal`，使其具体描述本章唯一场景目标 |
| `character_fidelity` 评分低 | `KeyCharacterIds` 指向了不该出场的角色 | 检查并更新 `KeyCharacterIds` |
| `temporal_boundary` 评分低 | 本章内容超越了预定时间范围 | 明确 `Goal` 中的时间边界 |
| `continuity` 评分低 | 与上一章衔接不自然 | 检查上一章 `DraftSummary` 是否准确 |
| `reveal_compliance` 评分低 | 揭示了超出当前章节权限的信息 | 调整 `AllowedRevealLevel` 或修改 `Goal` 限制揭示范围 |

### 5.2 重新生成

修正规划字段后，直接重新调用 `POST /generate-draft` 即可，系统会重新构建 Contract 并执行完整 Pipeline。

---

## 6. Pipeline 执行过程说明

> 以下信息来自实际 E2E 执行日志，便于理解生成耗时分布：

```
Step 10 ContractBuild     ~800ms  构建章节契约（角色/规划/衔接）
Step 20 TokenBudget         ~2ms  分配 Token 预算
Step 30 CharacterContext   ~170ms 加载本章角色卡
Step 31 TimelineContext    ~190ms 加载时间线事件
Step 32 WorldRuleContext   ~130ms 加载世界规则
Step 33 ContinuityContext  ~200ms 加载上章锚点 + 近期摘要
Step 34 FactContext        ~510ms 加载正典事实
Step 35 NovelContext      ~2200ms 语义检索原著相关片段（仅续写模式）
Step 40 PromptCompile      ~130ms 渲染 Prompt + Token 裁剪
Step 50 LlmGenerate     ~40000ms 调用 LLM 生成草稿正文（最耗时）
Step 60 StructuralValidate    0ms 零 LLM 成本基础校验（字数/格式）
Step 70 SemanticJudge     ~7000ms LLM 语义评分（5 个维度）
Step 75 TargetedRepair   ~27000ms 定向修复（评分 0.4-0.7 时触发，最多 2 轮）
Step 80 SummaryGround     ~1400ms 摘要事实性校正
Step 90 Commit              ~500ms 写入数据库 + 状态转换
```

**总耗时估算：**
- 原创模式（无修复）：约 55-70 秒
- 原创模式（含 1 轮修复）：约 80-110 秒
- 续写模式（含 NovelContext）：额外 +2-5 秒

---

## 7. 生成质量要素检查清单

在触发生成前，建议按以下清单检查章节规划质量：

```
□ Goal 字段：描述本章唯一、明确的场景目标（不要写成"两人相遇，推进感情"这类模糊描述）
□ Goal 字段：不包含后续章节才会发生的事件
□ Conflict 字段：本章核心矛盾点已填写
□ EmotionCurve 字段：情绪弧线走向已标注
□ KeyCharacterIds：仅包含本章出场的角色（不要把整部小说角色都加进去）
□ MustIncludePoints：重要节拍（至少 2-3 个）
□ 上一章状态为 Drafting/Finalized（保证衔接锚点存在）
□ 上一章 DraftSummary 准确（RE 重构后已自动校正，一般无需手动检查）
```

---

## 8. 调试参考

### 查看 GenerationRecord

每次生成都会在 `generation_records` 表中留下记录，包含：
- `task_type = "chapter-draft"`
- `skill_name = "DraftPipeline"`
- `prompt_version = "RE-v1"`
- 实际使用的模型名称
- 总耗时 `duration_ms`
- 是否成功 `success`
- 错误信息 `error_message`

### Hangfire Dashboard

访问 `/hangfire` 可查看：
- 已入队 / 进行中 / 已完成 / 失败的 Job
- 每个 Job 的完整日志输出（含 Pipeline 各 Step 的 Info 日志）
- 失败 Job 的异常堆栈

### 日志关键词过滤

| 关键词 | 含义 |
|--------|------|
| `[ChapterDraft] Start` | Job 开始执行 |
| `Pipeline 启动` | Pipeline.RunAsync 开始 |
| `Contract 构建完成` | 契约构建成功，`Beats=N` 显示节拍数 |
| `LLM 生成完成` | 草稿正文生成成功，`正文长度=N` |
| `SemanticJudge 结果` | 验证评分，`overall=X, passed=T/F` |
| `定向修复 Round N/2` | 触发了第 N 次修复 |
| `修复后 Judge 评分` | 修复后重新评分 |
| `[SummaryGrounder]` | 摘要被校正 |
| `Commit 完成` | 成功写入数据库 |
| `Pipeline 完成` | 整个 Pipeline 成功结束，含各步骤耗时 |
