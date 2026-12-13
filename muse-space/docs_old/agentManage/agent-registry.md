# MuseSpace Agent 注册表

> 本文档记录项目中所有已注册的 Agent 角色，包括名称、功能、输入输出契约、所在源码位置，供开发维护使用。
>
> 更新规则：**新增 / 修改 / 下线任何 Agent，必须同步更新本文档。**
>
> 最后更新：2026-05-18

---

## 目录

- [基础设施](#一基础设施)
- [提取型 Agent（5 个）](#二提取型-agent)
- [规划型 Agent（4 个）](#三规划型-agent)
- [守护型 Agent（4 个）](#四守护型-agent)
- [项目管理 Agent（1 个）](#五项目管理-agent)
- [注册位置](#六注册位置)
- [新增 Agent 操作流程](#七新增-agent-操作流程)

---

## 一、基础设施

### 核心抽象

| 类型 | 路径 | 说明 |
|---|---|---|
| `AgentDefinition` | `Application/Abstractions/Agents/AgentDefinition.cs` | Agent 元数据（名称、描述、System Prompt、工具列表、最大步数） |
| `IAgentRunner` | `Application/Abstractions/Agents/IAgentRunner.cs` | 执行入口，`RunAsync(agentName, userInput, context)` |
| `AgentRunContext` | `Application/Abstractions/Agents/AgentRunContext.cs` | 执行上下文（UserId、ProjectId、RunId、参数字典） |
| `AgentRunResult` | `Application/Abstractions/Agents/AgentRunResult.cs` | 执行结果（Success、Output、Steps、Token 消耗、耗时） |
| `IAgentTool` | `Application/Abstractions/Agents/IAgentTool.cs` | 工具接口（P1 阶段工具调用用） |
| `AgentStep` / `AgentStepType` | `Application/Abstractions/Agents/AgentStep.cs` | 单步记录（LlmResponse / ToolCall / ToolResult） |
| `AgentRunner`（实现） | `Infrastructure/Agents/AgentRunner.cs` | 实际执行，含 Feature Flag、持久化、日志 |

### 领域实体

| 实体 | 路径 | 说明 |
|---|---|---|
| `AgentRun` | `Domain/Entities/AgentRun.cs` | 每次执行记录（Token/耗时/状态/输入输出预览） |
| `AgentSuggestion` | `Domain/Entities/AgentSuggestion.cs` | Agent 产出的建议条目，走审核流 |
| `SuggestionStatus` | `Domain/Enums/SuggestionStatus.cs` | `Pending → Accepted → Applied / Ignored` |

### Feature Flag

`AgentRunner` 启动时读取配置节 `Agents:Disabled`（字符串数组），列入其中的 agentName 会被立即拒绝执行并返回失败结果，无需重启即可通过热重载生效。

```json
// appsettings.json 示例
"Agents": {
  "Disabled": []
}
```

---

## 二、提取型 Agent

> 从原著/文本中提取结构化资产，输出供用户审核的 `AgentSuggestion`。

---

### `character-extract` — 角色卡提取

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/CharacterExtractAgentDefinition.cs` |
| **描述** | 从原著片段中提取角色信息 |
| **MaxSteps** | 1（无工具调用） |

**输入（userInput）**
- 原著文本片段（由调用方拼入 prompt）
- 可附加指令：提取单个角色 或 提取所有角色

**输出 JSON 结构**

```json
// 单角色（用户指定某一角色时）
{
  "name": "角色名",
  "age": 18,
  "role": "主角",
  "category": "主角/配角/反派/龙套/其他",
  "personalitySummary": "性格概述（100字内）",
  "motivation": "核心动机",
  "speakingStyle": "说话方式特点",
  "forbiddenBehaviors": "绝不会做的事",
  "currentState": "当前状态"
}

// 多角色（提取所有时，返回数组，主角排第一）
[ { ...同上... }, ... ]
```

---

### `worldrule-extract` — 世界观规则提取

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/WorldRuleExtractionAgentDefinition.cs` |
| **描述** | 从原著片段中提取世界设定规则 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
[
  {
    "title": "规则名称",
    "category": "能力体系 | 社会制度 | 物理法则 | 禁忌",
    "description": "规则详细描述",
    "priority": 1,
    "isHardConstraint": true
  }
]
```

---

### `styleprofile-extract` — 文风画像提取

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/StyleProfileExtractionAgentDefinition.cs` |
| **描述** | 从原著片段中归纳文风画像 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "name": "冷硬写实风",
  "tone": "冷峻",
  "sentenceLengthPreference": "短句为主",
  "dialogueRatio": "高",
  "descriptionDensity": "简洁",
  "forbiddenExpressions": "不使用的表达",
  "sampleReferenceText": "最能代表文风的原文片段（≤200字）"
}
```

---

### `chapter-event-extract` — 章节事件提取

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/ChapterEventExtractionAgentDefinition.cs` |
| **描述** | 从章节正文抽取结构化事件，用于时间线 / 重复事件守护 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "events": [
    {
      "eventType": "Proposal | RejectMarriage | Engagement | Marriage | Breakup | IdentityReveal | MemoryLoss | MemoryRecover | Death | SeriousInjury | Awakening | Battle | Reconcile | Betrayal | Pact | Custom",
      "eventText": "1-2 句客观陈述",
      "actorNames": ["角色名"],
      "targetNames": ["角色名"],
      "location": "地点",
      "timePoint": "中元节当夜",
      "importance": "High | Medium | Low",
      "isIrreversible": true,
      "order": 1
    }
  ]
}
```

> ⚠️ `isIrreversible=true` 意味着后续章节同一组人不应再发生同类型事件（如不可第二次求婚）。

---

### `canon-fact-extract` — 固定事实提取

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/CanonFactExtractionAgentDefinition.cs` |
| **描述** | 从章节正文提取关系/身份/生死等固定事实，写入 Canon Ledger |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "newFacts": [
    {
      "factType": "Relationship | Identity | LifeStatus | WorldState | UniqueEvent",
      "subjectName": "角色名",
      "objectName": "另一角色名（Relationship 类必填）",
      "factKey": "Relationship:A-B | Identity:A | UniqueEvent:proposal:A-B",
      "factValue": "Engaged | Married | Exposed | Dead | Happened ...",
      "confidence": 0.95,
      "isLocked": true,
      "notes": "出处片段（1句话）"
    }
  ],
  "invalidations": [
    { "factKey": "已有事实的 factKey", "reason": "推翻依据" }
  ]
}
```

---

## 三、规划型 Agent

> 生成大纲、章节计划等创作骨架内容。

---

### `outline-plan` — 大纲规划

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/OutlinePlanAgentDefinition.cs` |
| **描述** | 根据项目设定和用户目标生成分卷结构章节大纲 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "volumes": [
    {
      "number": 1,
      "title": "卷一·风起",
      "theme": "主角觉醒，世界初现",
      "chapters": [
        { "number": 1, "title": "风暴前夕", "goal": "建立世界背景和主角日常", "summary": "..." }
      ]
    }
  ]
}
```

> 注：章节 number 在整个大纲中跨卷连续递增；卷数控制在 2~6 卷。

---

### `chapter-plan` — 章节计划生成

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/ChapterPlanGenerationAgentDefinition.cs` |
| **描述** | 根据章节大纲条目生成写作计划（冲突/情感曲线/关键角色/必中要点） |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "conflict": "核心冲突描述（1~2句）",
  "emotionCurve": "平静→好奇→惊愕→愤怒→决断",
  "keyCharacterIds": ["<guid>", "<guid>"],
  "mustIncludePoints": ["要点1", "要点2", "要点3"]
}
```

---

### `outline-adjust` — 大纲局部调整

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/OutlineAdjustAgentDefinition.cs` |
| **描述** | 对指定章节范围进行展开（1章→N章）或合并（N章→M章） |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "deleteNumbers": [3, 4, 5],
  "insertChapters": [
    { "number": 0, "title": "初遇风波", "goal": "...", "summary": "..." }
  ]
}
```

> 注：`insertChapters` 中 `number` 填 0，后端重新分配编号。

---

### `character-generate` — 角色卡生成

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/CharacterGenerationAgentDefinition.cs` |
| **描述** | 根据用户文字描述生成完整的结构化角色卡 |
| **MaxSteps** | 1 |

**输出 JSON 结构**（与 `character-extract` 单角色格式一致）

```json
{
  "name": "角色全名",
  "age": 25,
  "role": "主角",
  "category": "主角",
  "personalitySummary": "...",
  "motivation": "...",
  "speakingStyle": "...",
  "forbiddenBehaviors": "...",
  "currentState": "..."
}
```

---

## 四、守护型 Agent

> 对已有草稿做一致性校验，输出问题列表供作者修改参考。

---

### `consistency-check` — 世界观一致性检查

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/ConsistencyCheckAgentDefinition.cs` |
| **描述** | 分析草稿文本与世界观规则的冲突 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
[
  {
    "ruleName": "被违反的规则标题",
    "severity": "high | medium | low",
    "conflictSnippet": "草稿中冲突片段（≤100字）",
    "explanation": "为什么与规则冲突",
    "suggestion": "修正建议"
  }
]
```

> 无冲突时返回 `[]`。硬约束（`IsHardConstraint=true`）违反通常标记为 `high`。

---

### `character-consistency` — 角色一致性检查

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/CharacterConsistencyAgentDefinition.cs` |
| **描述** | 分析草稿与角色卡设定的矛盾点 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
[
  {
    "characterName": "角色名",
    "conflictType": "禁止行为 | 性格偏差 | 动机冲突 | 说话风格 | 状态矛盾",
    "severity": "high | medium | low",
    "conflictSnippet": "草稿冲突片段（≤100字）",
    "explanation": "为什么与设定冲突",
    "suggestion": "修正建议"
  }
]
```

> 严重程度参考：禁止行为违反 = `high`，性格/动机偏差 = `medium`，说话风格不符 = `low`。

---

### `style-consistency` — 文风一致性审查

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/StyleConsistencyAgentDefinition.cs` |
| **描述** | 审查草稿与项目文风画像的偏离点 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
[
  {
    "dimension": "语气 | 句式节奏 | 修辞偏好 | 词汇语域 | 情感呈现",
    "severity": "high | medium | low",
    "excerpt": "原文证据片段（≤40字）",
    "issue": "具体偏离说明",
    "suggestion": "建议改为..."
  }
]
```

> 总条数控制在 0~6 之间；草稿基本符合时返回 `[]`。

---

### `plot-thread-tracking` — 伏笔追踪

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/PlotThreadTrackingAgentDefinition.cs` |
| **描述** | 分析草稿对已有伏笔的推进/回收，并发现新埋伏 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "newThreads": [
    { "title": "线索名", "description": "描述", "importance": "High | Medium | Low" }
  ],
  "updates": [
    { "id": "<PlotThread.Id>", "newStatus": "Introduced | Active | PaidOff | Abandoned", "reason": "依据" }
  ],
  "notes": "整体观察（可空）"
}
```

---

## 五、项目管理 Agent

---

### `project-summary` — 项目进展摘要

| 项 | 值 |
|---|---|
| **源码** | `Application/Services/Agents/ProjectSummaryAgentDefinition.cs` |
| **描述** | 汇总项目当前进展并给出下一步行动建议 |
| **MaxSteps** | 1 |

**输出 JSON 结构**

```json
{
  "headline": "已完成 12/40 章草稿，整体节奏偏紧",
  "highlights": ["亮点1", "亮点2"],
  "risks": ["风险1", "风险2"],
  "nextActions": ["建议1（≤40字）", "建议2"]
}
```

---

## 六、注册位置

所有 Agent 在启动时通过 DI 统一注册：

**文件**：`src/MuseSpace.Api/Extensions/ServiceCollectionExtensions.cs`（约第 151~164 行）

```csharp
services.AddSingleton(CharacterExtractAgentDefinition.Create());
services.AddSingleton(ConsistencyCheckAgentDefinition.Create());
services.AddSingleton(CharacterConsistencyAgentDefinition.Create());
services.AddSingleton(OutlinePlanAgentDefinition.Create());
services.AddSingleton(WorldRuleExtractionAgentDefinition.Create());
services.AddSingleton(StyleProfileExtractionAgentDefinition.Create());
services.AddSingleton(ChapterPlanGenerationAgentDefinition.Create());
services.AddSingleton(StyleConsistencyAgentDefinition.Create());
services.AddSingleton(ProjectSummaryAgentDefinition.Create());
services.AddSingleton(PlotThreadTrackingAgentDefinition.Create());
services.AddSingleton(ChapterEventExtractionAgentDefinition.Create());
services.AddSingleton(CanonFactExtractionAgentDefinition.Create());
services.AddSingleton(OutlineAdjustAgentDefinition.Create());
services.AddSingleton(CharacterGenerationAgentDefinition.Create());
```

`AgentRunner` 在构造时通过 `IEnumerable<AgentDefinition>` 收集所有注册项，建立 `agentName → definition` 字典（大小写不敏感）。

---

## 七、新增 Agent 操作流程

1. 在 `src/MuseSpace.Application/Services/Agents/` 下新建 `XxxAgentDefinition.cs`
   - 定义 `public const string AgentName = "kebab-case-name";`
   - 实现 `public static AgentDefinition Create()` 方法
   - `MaxSteps = 1`（P0 无工具）；如需工具调用则同步实现 `IAgentTool` 并填入 `ToolNames`

2. 在 `ServiceCollectionExtensions.cs` Agent 注册区追加：
   ```csharp
   services.AddSingleton(XxxAgentDefinition.Create());
   ```

3. 在前端 `muse-space-web/src/api/agentTasks.ts` 的 `AgentType` 联合类型中追加新名称

4. **同步更新本文档**（`docs/agentManage/agent-registry.md`）

5. 若需紧急下线，在 `appsettings.json` 的 `Agents:Disabled` 数组中添加该 agentName，无需代码变更

---

## 附：Agent 名称速查

| agentName | 类别 | 中文描述 |
|---|---|---|
| `character-extract` | 提取 | 从原著提取角色卡 |
| `worldrule-extract` | 提取 | 从原著提取世界观规则 |
| `styleprofile-extract` | 提取 | 从原著提取文风画像 |
| `chapter-event-extract` | 提取 | 从章节提取结构化事件（时间线） |
| `canon-fact-extract` | 提取 | 从章节提取正典固定事实 |
| `outline-plan` | 规划 | 生成分卷章节大纲 |
| `chapter-plan` | 规划 | 生成章节写作计划 |
| `outline-adjust` | 规划 | 局部调整已有大纲 |
| `character-generate` | 规划 | 根据描述生成角色卡 |
| `consistency-check` | 守护 | 世界观一致性检查 |
| `character-consistency` | 守护 | 角色一致性检查 |
| `style-consistency` | 守护 | 文风一致性审查 |
| `plot-thread-tracking` | 守护 | 伏笔追踪 |
| `project-summary` | 管理 | 项目进展摘要 |
