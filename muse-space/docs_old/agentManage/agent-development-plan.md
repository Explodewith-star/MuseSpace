# 创作质量增强 Agent 实施方案

> 在现有 14 个 Agent（提取/守护/规划/管理）基础上，新增 4 个面向**创作质量**的 Agent，按优先级分 4 阶段交付。
>
> 复用 `IAgentRunner` + `AgentSuggestion` + `IAgentProgressNotifier` 体系，新增 1 个实体字段 + 4 个 AgentDefinition + 4 个 Job + 2 个 SuggestionCategory + 4 个 BackgroundTaskType 枚举值。
>
> 创建时间：2026-05-21

---

## 目录

- [总览与依赖关系](#总览与依赖关系)
- [P1 章节结构化摘要 Agent](#p1-章节结构化摘要-agent)
- [P2 草稿达成度评估 Agent](#p2-草稿达成度评估-agent)
- [P3 伏笔种植建议 Agent](#p3-伏笔种植建议-agent)
- [P4 情节因果审查 Agent](#p4-情节因果审查-agent)
- [关键文件变更矩阵](#关键文件变更矩阵)
- [验证方式](#验证方式)
- [关键决策](#关键决策)
- [后续扩展方向](#后续扩展方向)

---

## 总览与依赖关系

```
P1 (ChapterSummary) ──┬── 无前置依赖 ─── 产出供 P4 和 StoryContextBuilder 使用
P2 (DraftQualityEval) ┘   可与 P1 并行开发

P3 (ForeshadowingSugg) ──── 独立（依赖已有 PlotThread + Outline 体系）

P4 (PlotHoleDetection) ──── 强依赖 P1（需要结构化 DraftSummary 作为输入）
```

| 阶段 | Agent 名称 | 解决的核心问题 |
|------|-----------|--------------|
| P1 | `chapter-summary` | 历史摘要质量不稳定，后续章节上下文降级 |
| P2 | `draft-quality-eval` | 草稿生成后无机制校验是否达成 Goal/Conflict/EmotionCurve |
| P3 | `foreshadowing-suggest` | 缺少前瞻性伏笔种植建议，只有回溯性追踪 |
| P4 | `plot-hole-detection` | 跨章节因果逻辑漏洞无人检查 |

---

## P1 章节结构化摘要 Agent

### 背景与问题

`StoryContextBuilder` 构建后续章节上下文时，从 `chapter.Summary` 读取最近 3 章摘要注入 Prompt。但：
- `Summary` 字段经常为空或由用户手动填写，质量不稳定
- 普通散文式摘要无法让 `StoryContextBuilder` 按需取用特定维度

结构化摘要是整个上下文质量的**基础设施**，也是 P4 的前置依赖。

### 设计

| 项 | 值 |
|---|---|
| agentName | `chapter-summary` |
| 类别 | 提取型 |
| MaxSteps | 1 |
| 触发时机 | `ChapterDraftJob` / `ChapterDraftRevisionJob` 完成后链式触发；可手动触发 |
| 产出方式 | 覆写 `Chapter.DraftSummary` 字段（不写 AgentSuggestion，直接落库） |

### Agent System Prompt 要点

- 输入：本章完整草稿 + 项目设定 + 本章 Goal/Conflict/EmotionCurve
- 必须输出四维结构化 JSON，不允许散文
- 每维度 1-2 句，总输出控制在 200 字以内
- 不添加主观评价，只做客观提炼

### 输出 JSON 结构

```json
{
  "plotProgression": "情节进展摘要（1-2句）",
  "characterStateChanges": "角色A→新状态；角色B→新状态",
  "foreshadowingStatus": "伏笔X从 Introduced→Active；新出现物件暗示",
  "emotionalLanding": "情感落点（如：愤怒+孤独，章尾雪夜独行）"
}
```

### Job 执行流程

```
1. 读取 chapter.DraftText（非空才执行，否则 skip）
2. 读取项目设定（ProjectSummary + 当前章 Goal/Conflict/EmotionCurve）
3. 组装 userPrompt
4. 调用 IAgentRunner.RunAsync("chapter-summary", prompt, ctx)
5. 解析 JSON → 拼接为单段摘要文本 → 覆写 chapter.DraftSummary
6. SaveAsync → NotifyDone
```

### StoryContextBuilder 消费改动

```csharp
// 现有逻辑
var summary = c.Summary;

// 改为
var summary = !string.IsNullOrWhiteSpace(c.DraftSummary) ? c.DraftSummary : c.Summary;
```

格式化为：`第N章《标题》— {plotProgression} | 角色：{characterStateChanges}`

### 新增 / 修改文件清单

| 操作 | 文件 |
|------|------|
| ✨ 新建 | `Application/Services/Agents/ChapterSummaryAgentDefinition.cs` |
| ✨ 新建 | `Infrastructure/Jobs/ChapterSummaryJob.cs` |
| ✨ 新建 | EF Migration（添加 `draft_summary` text 列） |
| ✏️ 修改 | `Domain/Entities/Chapter.cs` — 新增 `public string? DraftSummary { get; set; }` |
| ✏️ 修改 | `Domain/Enums/BackgroundTaskType.cs` — 新增 `ChapterSummary = 11` |
| ✏️ 修改 | `Infrastructure/Jobs/ChapterDraftJob.cs` — 链尾追加 `Enqueue<ChapterSummaryJob>` |
| ✏️ 修改 | `Infrastructure/Jobs/ChapterDraftRevisionJob.cs` — 同上 |
| ✏️ 修改 | `Infrastructure/Story/StoryContextBuilder.cs` — DraftSummary 优先读取 |
| ✏️ 修改 | `Api/Extensions/ServiceCollectionExtensions.cs` — 注册 AgentDefinition |
| ✏️ 修改 | `docs/agentManage/agent-registry.md` — 补充注册表 |

---

## P2 草稿达成度评估 Agent

### 背景与问题

Chapter 实体有明确的创作目标字段：
- `Goal`（场景目标）
- `Conflict`（核心冲突）
- `EmotionCurve`（情感曲线）
- `MustIncludePoints`（必达要点）

这些字段在生成 Prompt 时被注入，但**生成后没有任何机制校验草稿是否真正达标**。

| 常见失败 | 示例 |
|---------|------|
| Goal 未达成 | Goal = "两人正式决裂"，草稿写成争吵后和好 |
| EmotionCurve 断层 | 设定"平静→紧张→爆发→余韵"，全程平淡 |
| 冲突虎头蛇尾 | Conflict = "被迫选择出卖盟友"，草稿回避了这个选择 |
| 要点遗漏 | 5 个 MustIncludePoints 只命中了 2 个 |

### 设计

| 项 | 值 |
|---|---|
| agentName | `draft-quality-eval` |
| 类别 | 守护型 |
| MaxSteps | 1 |
| 触发时机 | `ChapterDraftJob` 完成后链式触发（与守护型 Agent 并列） |
| 产出方式 | 写入 `AgentSuggestion`（category = `DraftQuality`，targetEntityId = chapterId） |

### Agent System Prompt 要点

- 输入：完整草稿 + Goal + Conflict + EmotionCurve + MustIncludePoints
- 对照每个目标维度逐一打分（1-10），给出具体缺失/偏差描述
- 总分低于 6 时必须给出至少一条可执行改进建议
- 引用草稿中具体段落作为证据

### 输出 JSON 结构

```json
{
  "scores": {
    "goalAchievement": 8,
    "conflictExecution": 6,
    "emotionCurveMatch": 7,
    "narrativePace": 7,
    "mustIncludeHitRate": 3
  },
  "issues": [
    {
      "dimension": "conflictExecution",
      "severity": "high",
      "description": "核心冲突'被迫选择出卖盟友'在草稿中被回避，主角轻松脱身无抉择",
      "excerpt": "引用草稿片段（≤80字）",
      "suggestion": "建议在第3段增加盟友要求主角表态的对峙场景"
    }
  ],
  "overallScore": 7,
  "summary": "场景目标基本达成，但核心冲突执行不足，建议强化对立面"
}
```

### Job 执行流程

```
1. 读取 chapter（DraftText + Goal + Conflict + EmotionCurve + MustIncludePoints）
2. 组装 userPrompt（目标 + 草稿）
3. 调用 IAgentRunner.RunAsync("draft-quality-eval", prompt, ctx)
4. 解析 JSON
5. 写入 AgentSuggestion（title 含 overallScore，contentJson = 完整输出）
6. NotifyDone（消息含评分概要）
```

### 前端消费

- 草稿详情页新增"评估结果"卡片
- 各维度分数用颜色标识（≥8 绿 / 6-7 黄 / <6 红）
- `issues` 列表展示可执行改进建议
- 点击"修改草稿"时，可将 issues.suggestion 预填入 RevisionInstruction

### 新增 / 修改文件清单

| 操作 | 文件 |
|------|------|
| ✨ 新建 | `Application/Services/Agents/DraftQualityEvaluationAgentDefinition.cs` |
| ✨ 新建 | `Infrastructure/Jobs/DraftQualityEvaluationJob.cs` |
| ✏️ 修改 | `Domain/Enums/BackgroundTaskType.cs` — `DraftQualityEvaluation = 12` |
| ✏️ 修改 | `Contracts/Suggestions/SuggestionCategories.cs` — `DraftQuality` |
| ✏️ 修改 | `Infrastructure/Jobs/ChapterDraftJob.cs` — 链尾追加 Enqueue |
| ✏️ 修改 | `Api/Extensions/ServiceCollectionExtensions.cs` — 注册 |
| ✏️ 修改 | `docs/agentManage/agent-registry.md` |

---

## P3 伏笔种植建议 Agent

### 背景与问题

现有 `plot-thread-tracking` Agent 是**回溯性**的：在草稿生成后分析"已发生了什么伏笔"。

完全缺失的是**前瞻性建议**：根据后续大纲内容，在创作当前章节之前告诉用户"你现在应该为未来情节种下什么伏笔"。

伏笔管理是中长篇创作最难的环节之一。优秀的伏笔需要提前多章铺设，靠人脑记忆容易遗漏。

### 设计

| 项 | 值 |
|---|---|
| agentName | `foreshadowing-suggest` |
| 类别 | 规划型 |
| MaxSteps | 1 |
| 触发时机 | `ChapterAutoPlanJob` 完成后链式触发；章节详情页手动触发按钮 |
| 产出方式 | 写入 `AgentSuggestion`（category = `ForeshadowingSuggestion`，targetEntityId = chapterId） |

### Agent System Prompt 要点

- 输入：当前章节信息 + 后续 5-10 章大纲 + 现有 PlotThread 列表 + 关键角色卡
- 站在"编辑顾问"视角，为当前章节推荐 1-5 条伏笔种植点
- 必须说明：伏笔内容 + 预计回收章节 + 使用的叙事技法
- 不得建议与现有 Active 伏笔重复的内容

### 输出 JSON 结构

```json
{
  "suggestions": [
    {
      "targetChapterNumber": 8,
      "relatedFutureChapter": 15,
      "description": "C 的背叛在第15章发生，建议本章安排 C 面对利益时的轻微妥协或不安表情",
      "importance": "High",
      "technique": "行为暗示 | 物件伏笔 | 对话暗线 | 环境隐喻 | 梦境/闪回",
      "relatedCharacterNames": ["C"],
      "relatedPlotThreadId": null
    }
  ],
  "notes": "本章处于第二卷中段，适合密集种植第三卷高潮伏笔"
}
```

### Job 执行流程

```
1. 读取当前章节（Number + Goal + Title）
2. 读取后续 5-10 章大纲条目（按 Number 升序，取 Title + Goal + Summary）
3. 读取 Active/Introduced 状态的 PlotThread（top 15）
4. 读取 KeyCharacterIds 对应的角色卡简述
5. 组装 userPrompt
6. 调用 IAgentRunner.RunAsync("foreshadowing-suggest", prompt, ctx)
7. 解析 JSON → 为每条 suggestion 创建 AgentSuggestion
8. NotifyDone
```

### 与 PlotThread 体系联动

- 建议被用户 Accept 后：
  - 如 `relatedPlotThreadId` 非空，更新该 PlotThread 的 `ExpectedResolveByChapterNumber`
  - 如为全新伏笔，自动创建新 PlotThread（status=Introduced，plantedInChapterId=当前章）

### 新增 / 修改文件清单

| 操作 | 文件 |
|------|------|
| ✨ 新建 | `Application/Services/Agents/ForeshadowingSuggestionAgentDefinition.cs` |
| ✨ 新建 | `Infrastructure/Jobs/ForeshadowingSuggestionJob.cs` |
| ✏️ 修改 | `Domain/Enums/BackgroundTaskType.cs` — `ForeshadowingSuggestion = 13` |
| ✏️ 修改 | `Contracts/Suggestions/SuggestionCategories.cs` — `ForeshadowingSuggestion` |
| ✏️ 修改 | `Infrastructure/Jobs/ChapterAutoPlanJob.cs`（可选）— 链尾追加 |
| ✏️ 修改 | `Api/Extensions/ServiceCollectionExtensions.cs` — 注册 |
| ✏️ 修改 | `docs/agentManage/agent-registry.md` |

---

## P4 情节因果审查 Agent

### 背景与问题

`CanonConflictCheckJob` 做的是**点对点事实冲突**（新事实 vs 已锁定事实）。但它无法检查**跨章节因果链**：

| 漏洞类型 | 示例 | 现有系统能否发现 |
|---------|------|:---------------:|
| 位移漏洞 | ch5 说"明日去北境"，ch8 仍在京城无交代 | ❌ |
| 信息泄露 | ch6 秘密只告诉了 A，ch7 B 却知道了 | ❌ |
| 动机断裂 | ch10 突然帮助仇人，无任何铺垫 | ❌ |
| 道具凭空 | ch3 引入毒药，ch12 使用时未说明获取途径 | ❌ |
| 时间线矛盾 | ch4 说"三日后出发"，ch5（同日）就已到达千里之外 | ❌ |

这些问题一旦发布后被读者发现，会严重损害作品可信度。

### 设计

| 项 | 值 |
|---|---|
| agentName | `plot-hole-detection` |
| 类别 | 守护型 |
| MaxSteps | 1 |
| 触发时机 | 手动触发（用户指定章节范围）；可选：BatchDraft 每完成 5 章自动触发 |
| 产出方式 | 写入 `AgentSuggestion`（category = `CanonFact`，severity = Blocking/Warning） |

### Agent System Prompt 要点

- 输入：滑动窗口内（5 章）的 DraftSummary + ChapterEvents + CanonFacts + 角色状态
- 专注因果逻辑，不重复做一致性检查（已有专门 Agent）
- 5 种漏洞类型各自独立判断
- 不确定的不要报（避免误报），只报有高置信度证据的漏洞
- 整体连贯度评分 1-10

### 输出 JSON 结构

```json
{
  "holes": [
    {
      "type": "LocationGap | InformationLeak | MotivationBreak | PropGap | TimelineGap",
      "severity": "high | medium | low",
      "involvedChapters": [5, 8],
      "description": "主角第5章表示'明日启程去北境'，第8章仍在京城无任何交代",
      "involvedCharacters": ["主角"],
      "suggestion": "在第6-7章增加行程被突发事件打断的描写"
    }
  ],
  "overallCoherence": 8,
  "notes": "整体因果链连贯，仅发现1处位移漏洞"
}
```

### Job 执行流程

```
1. 接收参数：projectId, startChapterNumber, endChapterNumber, userId
2. 读取范围内的章节列表（按 Number 升序）
3. 收集每章的 DraftSummary（P1 产出）
4. 收集每章的 ChapterEvents
5. 收集相关 CanonFacts（locked + recent soft）
6. 收集关键角色当前状态
7. 组装 userPrompt（按章节顺序排列）
8. 调用 IAgentRunner.RunAsync("plot-hole-detection", prompt, ctx)
9. 解析 JSON → 每个 hole 创建一条 AgentSuggestion
10. NotifyDone（消息含漏洞数量和整体评分）
```

### API 端点

```
POST /api/projects/{projectId}/chapters/check-plot-holes
Body: { "startChapterNumber": 1, "endChapterNumber": 10 }
Response: { "taskId": "<hangfire-job-id>" }
```

### 新增 / 修改文件清单

| 操作 | 文件 |
|------|------|
| ✨ 新建 | `Application/Services/Agents/PlotHoleDetectionAgentDefinition.cs` |
| ✨ 新建 | `Infrastructure/Jobs/PlotHoleDetectionJob.cs` |
| ✏️ 修改 | `Domain/Enums/BackgroundTaskType.cs` — `PlotHoleDetection = 14` |
| ✏️ 修改 | `Api/Controllers/ChaptersController.cs` — 新端点 |
| ✏️ 修改 | `Api/Extensions/ServiceCollectionExtensions.cs` — 注册 |
| ✏️ 修改 | `docs/agentManage/agent-registry.md` |

---

## 关键文件变更矩阵

| 文件 | P1 | P2 | P3 | P4 |
|------|:--:|:--:|:--:|:--:|
| `Domain/Entities/Chapter.cs` | ✏️ | | | |
| `Domain/Enums/BackgroundTaskType.cs` | ✏️ | ✏️ | ✏️ | ✏️ |
| `Contracts/Suggestions/SuggestionCategories.cs` | | ✏️ | ✏️ | |
| `Application/Services/Agents/` 新 AgentDefinition | ✨ | ✨ | ✨ | ✨ |
| `Infrastructure/Jobs/` 新 Job | ✨ | ✨ | ✨ | ✨ |
| `Infrastructure/Jobs/ChapterDraftJob.cs` | ✏️ | ✏️ | | |
| `Infrastructure/Jobs/ChapterDraftRevisionJob.cs` | ✏️ | ✏️ | | |
| `Infrastructure/Jobs/ChapterAutoPlanJob.cs` | | | ✏️ | |
| `Infrastructure/Story/StoryContextBuilder.cs` | ✏️ | | | |
| `Api/Extensions/ServiceCollectionExtensions.cs` | ✏️ | ✏️ | ✏️ | ✏️ |
| `Api/Controllers/ChaptersController.cs` | | | | ✏️ |
| EF Migration | ✨ | | | |
| `docs/agentManage/agent-registry.md` | ✏️ | ✏️ | ✏️ | ✏️ |

---

## 验证方式

### P1 验证

- [ ] 生成草稿后，`chapter.DraftSummary` 被自动填充
- [ ] DraftSummary 为四维 JSON 结构（可验证字段存在性）
- [ ] `StoryContextBuilder` 注入的 `recentSummaries` 使用 DraftSummary 优先
- [ ] DraftSummary 为空时正确 fallback 到 Summary

### P2 验证

- [ ] 生成草稿后，`AgentSuggestion` 表出现 `DraftQuality` 类别条目
- [ ] 各维度评分 1-10 范围内，整体评分合理
- [ ] 故意写出不达标草稿时（如 Goal=决裂却写成和好），`goalAchievement` 评分明显低
- [ ] `mustIncludeHitRate` 正确计算命中数

### P3 验证

- [ ] 章节计划完成后出现 `ForeshadowingSuggestion` 类别建议
- [ ] `relatedFutureChapter` 引用的章节编号确实在大纲中存在
- [ ] 不重复建议已有 Active 状态的 PlotThread
- [ ] Accept 后正确创建新 PlotThread 或更新已有

### P4 验证

- [ ] 手动触发指定范围后，能检出故意埋入的因果漏洞
- [ ] 无漏洞时返回 `holes: []`，`overallCoherence` 评分合理
- [ ] 不与 `CanonConflictCheckJob` 重复检查同类问题
- [ ] 范围超出已有章节时正确报错

---

## 关键决策

| 决策 | 选项 | 选择 | 理由 |
|------|------|------|------|
| DraftSummary 更新策略 | 追加历史 vs 每次覆写 | **每次覆写** | 草稿可能被修改多次，旧摘要失效 |
| P2 低分是否阻断 | 阻断 vs 仅建议 | **仅建议** | 用户有最终决定权，避免过度干预 |
| P4 触发频率 | 每章 vs 每 5 章 vs 手动 | **手动 + 可选自动** | Token 成本高，5 章窗口分析约 4k input |
| P3 输出上限 | 不限 vs 固定 | **最多 5 条** | 避免信息过载，聚焦高价值建议 |
| 所有新 Agent 开关 | 硬编码 vs FeatureFlag | **FeatureFlag** | `Agents:Disabled` 数组可热关闭 |
| P4 与 CanonConflict 分工 | 合并 vs 独立 | **独立** | Canon 是确定性检查，P4 是 LLM 推理 |

---

## 后续扩展方向

以下 Agent 在 P1-P4 稳定后可进一步评估：

### 对话质量审查 Agent（`dialogue-quality`）

- 检查每个角色口吻是否符合角色卡 `speakingStyle`
- 检查对话是否推进情节（vs 无意义闲聊）
- 检查是否存在"信息填塞型对话"（角色说出不应知道的信息）
- 定位：守护型，与 `character-consistency` 并列触发

### 角色弧光追踪 Agent（`character-arc`）

- 追踪主要角色内在转变进度（认知/情感/信念）
- 检测"弧光停滞"（连续 N 章某角色无内在变化）
- 对照大纲预设的角色结局反推当前进度
- 定位：适合大纲完善后（E 阶段）引入

### 读者体验模拟 Agent（`reader-experience`）

- 模拟初次阅读者视角，标出信息不足/困惑的段落
- 检测"悬念断裂"（上章结尾留悬念，本章开头完全跳过）
- 评估章节结尾钩子强度
- 定位：Prompt 工程复杂，作为探索性课题

---

## 附：枚举值预留

```csharp
// BackgroundTaskType.cs
ChapterSummary = 11,
DraftQualityEvaluation = 12,
ForeshadowingSuggestion = 13,
PlotHoleDetection = 14,

// SuggestionCategories.cs
public const string DraftQuality = "DraftQuality";
public const string ForeshadowingSuggestion = "ForeshadowingSuggestion";
```
