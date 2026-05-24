# 创作引导 Agent 设计方案

> 文档状态：草稿  
> 创建日期：2026-05-23  
> 所属阶段：阶段 E 后续增强 / 独立功能模块  

---

## 1. 需求概述

### 1.1 背景

当前大纲规划流程是**一次性提交**模式：
- 用户在"AI 大纲规划"弹窗中填写目标 → 提交 → Agent 后台生成 → 建议审核

这个流程适合"知道自己要写什么"的作者，但对于**创意处于模糊阶段**的作者来说门槛较高：
- 不知道如何描述自己的创作意图
- 缺乏具体故事方向但有情感氛围感
- 想要在原著/已有内容基础上延伸，但不确定具体走向

### 1.2 目标

提供一个**对话式创作引导 Agent**，通过多轮问答帮助作者：
1. 理清创作意图（想写什么类型的剧情、情感弧度、涉及角色）
2. 在已有内容（原著 + 现有章节 + 角色 + 世界观）的基础上获得灵感
3. 一步一步确认创作方向
4. 最终将确认的方向转化为结构化大纲，进入现有的审核流程

### 1.3 核心约束

- **作者是主导**：Agent 引导而不替代作者决策，所有内容必须经作者确认才能生成大纲
- **流程闭环**：确认后的大纲走现有的 `AgentSuggestion → 审核 → Apply` 流程，不绕过审核层
- **持久化会话**：对话历史存入数据库，刷新页面不丢失进度
- **渐进增强**：不影响现有"AI 大纲规划"功能，两个入口并存

---

## 2. 整体架构

```
┌─────────────────────────────────────────────────────────────────────┐
│  前端：创作引导面板 (CreativeGuidancePanel.vue)                        │
│  ┌──────────────────────────────────────────────────────────────┐  │
│  │  会话消息列表（气泡式对话）                                        │  │
│  │  + 实时流式打字效果（SSE）                                        │  │
│  │  + 底部输入框 + 发送按钮                                          │  │
│  │  + 「确认并生成大纲」按钮（作者主动触发）                              │  │
│  └──────────────────────────────────────────────────────────────┘  │
└─────────────────────┬───────────────────────────────────────────────┘
                      │  HTTP (SSE streaming / JSON)
┌─────────────────────▼───────────────────────────────────────────────┐
│  API: CreativeSessionsController                                    │
│  POST   /projects/{id}/creative-sessions          → 开始会话         │
│  GET    /projects/{id}/creative-sessions/{sid}    → 获取会话状态      │
│  POST   /projects/{id}/creative-sessions/{sid}/messages → 发送消息   │
│  POST   /projects/{id}/creative-sessions/{sid}/confirm  → 确认生成   │
│  DELETE /projects/{id}/creative-sessions/{sid}    → 取消会话         │
└─────────────────────┬───────────────────────────────────────────────┘
                      │
┌─────────────────────▼───────────────────────────────────────────────┐
│  Application: CreativeSessionService                                │
│                                                                     │
│  StartSession  → 构建系统提示（注入原著摘要/角色/世界观/已有章节）           │
│  SendMessage   → 调用 ILlmClient.ChatWithHistoryAsync               │
│                  → 返回 SSE 流式 token                               │
│  Confirm       → 提取会话摘要 → 调用 OutlinePlanAgentDefinition        │
│                  → 写入 AgentSuggestion → 返回 suggestionId           │
└─────────────────────┬───────────────────────────────────────────────┘
                      │
          ┌───────────┴──────────┐
          ▼                      ▼
  ┌───────────────┐    ┌───────────────────────────────┐
  │  ILlmClient   │    │  现有机制（零改动）                │
  │  + ChatWith   │    │  OutlinePlanAgentDefinition    │
  │    History    │    │  AgentSuggestion               │
  │    Async()    │    │  SuggestionStatus 流转          │
  └───────────────┘    └───────────────────────────────┘
```

---

## 3. 数据模型

### 3.1 新增实体：`CreativeSession`

```csharp
public class CreativeSession
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>所属项目。</summary>
    public Guid StoryProjectId { get; set; }

    /// <summary>目标大纲（可选，null 表示新建大纲）。</summary>
    public Guid? StoryOutlineId { get; set; }

    /// <summary>会话状态。</summary>
    public CreativeSessionStatus Status { get; set; } = CreativeSessionStatus.Active;

    /// <summary>会话类型，当前仅支持 OutlinePlanning。</summary>
    public CreativeSessionType Type { get; set; } = CreativeSessionType.OutlinePlanning;

    /// <summary>启动时构建的系统提示（含注入的项目上下文快照）。</summary>
    public string SystemPrompt { get; set; } = string.Empty;

    /// <summary>确认后生成的大纲建议 ID。</summary>
    public Guid? ResultSuggestionId { get; set; }

    public Guid? UserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    public List<CreativeSessionMessage> Messages { get; set; } = [];
}

public enum CreativeSessionStatus { Active, Confirmed, Cancelled }
public enum CreativeSessionType { OutlinePlanning }
```

### 3.2 新增实体：`CreativeSessionMessage`

```csharp
public class CreativeSessionMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }

    /// <summary>"user" | "assistant"</summary>
    public string Role { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    /// <summary>消息用途，用于前端渲染差异化样式。</summary>
    public MessagePurpose Purpose { get; set; } = MessagePurpose.Chat;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum MessagePurpose { Chat, ContextSummary, ConfirmationRequest }
```

### 3.3 EF 迁移

新增两张表，通过常规 EF Core `DbContext` + Migration 落地：
- `creative_sessions`（含 `story_project_id`、`status`、`type`、`system_prompt`、`result_suggestion_id` 等列）
- `creative_session_messages`（含 `session_id` FK、`role`、`content`、`purpose` 等列）

---

## 4. Application 层设计

### 4.1 ILlmClient 扩展

现有 `ILlmClient` 只支持单轮。需要添加一个多轮重载（**纯增量接口，不改现有实现**）：

```csharp
public interface ILlmClient
{
    // 现有方法保持不变
    Task<LlmChatResult> ChatAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default);

    // 新增：多轮对话（传入完整 history）
    Task<LlmChatResult> ChatWithHistoryAsync(
        string systemPrompt,
        IReadOnlyList<LlmHistoryMessage> history,
        string userMessage,
        CancellationToken cancellationToken = default);

    // 新增：流式多轮对话（token 逐字返回，适合前端打字效果）
    IAsyncEnumerable<string> ChatWithHistoryStreamAsync(
        string systemPrompt,
        IReadOnlyList<LlmHistoryMessage> history,
        string userMessage,
        CancellationToken cancellationToken = default);
}

public record LlmHistoryMessage(string Role, string Content);
```

每个 LLM 客户端实现（DeepSeek、OpenRouter、Venice）各自实现 `messages[]` 拼接逻辑，复用已有的 `ChatCompletionRequest` 结构。

### 4.2 ICreativeSessionService

```csharp
public interface ICreativeSessionService
{
    /// <summary>开始新的创作引导会话，构建系统提示并写入初始问候消息。</summary>
    Task<CreativeSession> StartSessionAsync(
        Guid projectId,
        Guid? storyOutlineId,
        Guid? userId,
        CancellationToken ct = default);

    /// <summary>获取会话（含消息历史）。</summary>
    Task<CreativeSession?> GetSessionAsync(Guid sessionId, CancellationToken ct = default);

    /// <summary>
    /// 发送用户消息，调用 LLM 获取回复并持久化。
    /// 返回 IAsyncEnumerable<string> 以支持 SSE 流式输出。
    /// 流结束后，完整 assistant 消息写入 DB。
    /// </summary>
    IAsyncEnumerable<string> SendMessageStreamAsync(
        Guid sessionId,
        string userMessage,
        CancellationToken ct = default);

    /// <summary>确认并生成大纲，走 OutlinePlanAgent → AgentSuggestion 流程。</summary>
    Task<Guid> ConfirmAndGenerateOutlineAsync(
        Guid sessionId,
        CancellationToken ct = default);

    /// <summary>取消会话。</summary>
    Task CancelSessionAsync(Guid sessionId, CancellationToken ct = default);
}
```

### 4.3 创作引导 Agent 系统提示设计

会话启动时，`StartSessionAsync` 负责**动态构建 System Prompt**，将项目上下文注入。

```
你是一位专业的小说创作引导助手。你的任务不是替作者写故事，而是通过对话
帮助作者发现、梳理并确认自己真正想写的剧情方向。

【当前项目上下文】
{原著简介 / 已有章节摘要 / 核心角色列表 / 世界观要点}
（由 StoryContextBuilder 在启动时注入，不超过 2000 tokens）

【引导原则】
1. 每次只问一个问题，不要一次性抛出多个问题
2. 结合上下文中的已有内容给出具体建议（如"参考第X章中的XX设定"）
3. 尊重作者的想法，提出建议时用"你觉得/你是否考虑过"等商量语气
4. 对话节奏：感知意图 → 探索方向 → 具体化 → 确认摘要
5. 当你认为创作方向已经足够具体，在回复末尾**单独一行**输出以下标记：
   [[READY_TO_CONFIRM]]
   并附上对本次讨论的结构化摘要（plain text，供大纲生成器使用）

【对话流程参考】
- 第1-2轮：了解作者的模糊想法和情感目标
- 第3-4轮：探索具体的冲突、人物、场景
- 第5-6轮：明确章节数量范围和核心事件序列
- 第7轮（可选）：给出确认摘要，等待作者最终确认
```

### 4.4 确认流程（Confirm 逻辑）

`ConfirmAndGenerateOutlineAsync` 步骤：

```
1. 读取会话全部消息历史
2. 提取"确认摘要"：
   a. 优先取含 [[READY_TO_CONFIRM]] 的最后一条 assistant 消息的摘要部分
   b. 若无，则向 LLM 发送一条总结请求（非流式），提取结构化目标
3. 使用 OutlinePlanAgentDefinition 生成大纲：
   - userInput = 确认摘要 + 原著上下文（已在 SystemPrompt 中）
   - 调用现有 triggerOutlinePlan 流程（Hangfire Job）
4. 写入 AgentSuggestion（Category: Outline，Status: Pending）
5. 更新 CreativeSession.Status = Confirmed
             CreativeSession.ResultSuggestionId = 新建议ID
6. 返回 suggestionId
```

---

## 5. API 层设计

### 5.1 CreativeSessionsController

| Method | Path | 说明 |
|--------|------|------|
| `POST` | `/api/projects/{id}/creative-sessions` | 开始新会话（返回 CreativeSessionResponse） |
| `GET` | `/api/projects/{id}/creative-sessions/{sid}` | 获取会话 + 历史消息 |
| `POST` | `/api/projects/{id}/creative-sessions/{sid}/messages` | 发送消息（SSE 流式返回） |
| `POST` | `/api/projects/{id}/creative-sessions/{sid}/confirm` | 确认并生成大纲（返回 suggestionId） |
| `DELETE` | `/api/projects/{id}/creative-sessions/{sid}` | 取消会话 |

### 5.2 SSE 流式端点设计

`POST .../messages` 的 Response 为 `text/event-stream`：

```
Content-Type: text/event-stream
Cache-Control: no-cache

data: {"type":"token","content":"好的"}
data: {"type":"token","content":"，关于"}
data: {"type":"token","content":"这个剧情"}
...
data: {"type":"done","messageId":"uuid","ready":true}
```

- `type: token`：增量 token，前端拼接展示
- `type: done`：流结束，附带 `ready: true` 表示 Agent 已输出 `[[READY_TO_CONFIRM]]` 标记（前端据此高亮"确认并生成大纲"按钮）

---

## 6. 前端设计

### 6.1 触发入口

在 `views/projects/outline/index.vue` 的大纲操作区域，添加"创作引导"按钮（variant: secondary），与现有"AI 大纲规划"按钮并列：

```
[AI 大纲规划]  [创作引导]
```

### 6.2 面板布局

面板形态：**右侧抽屉（Drawer）**，宽度 420px，覆盖内容区但不遮挡左侧导航。

```
┌─────────────────────────────────────────┐
│ 创作引导                           [×]  │
│ ─────────────────────────────────────  │
│                                         │
│  [系统]  我已了解你的项目。你想规划      │
│          哪部分的剧情？                  │
│                                         │
│  [作者]  我想写主角第一次遭遇失败...     │
│                                         │
│  [系统]  很好，关于这次失败，是来自      │
│          内部还是外部的压力？            │
│          结合你的角色"李云"的设定...     │
│                          ↑ 流式打字中   │
│                                         │
│ ─────────────────────────────────────  │
│ [输入框...]              [发送 ↵]      │
│                                         │
│ [确认并生成大纲 →]（Agent 确认后高亮）  │
└─────────────────────────────────────────┘
```

### 6.3 组件结构

```
views/projects/outline/components/
└── CreativeGuidanceDrawer.vue     # 抽屉容器（控制开关、尺寸）
    └── CreativeGuidanceChat.vue   # 消息列表 + 输入框 + 确认按钮
```

### 6.4 状态管理

不引入全局 Store，使用页面私有 composable（`hooks.ts` 模式）：

```typescript
// views/projects/outline/hooks.ts 中新增

interface CreativeGuidanceState {
  sessionId: string | null
  messages: CreativeMessage[]
  isStreaming: boolean
  isReady: boolean       // Agent 输出 READY_TO_CONFIRM 后变为 true
  isConfirming: boolean
  drawerOpen: boolean
}
```

### 6.5 SSE 消费实现

```typescript
// 伪代码
async function sendMessage(content: string) {
  isStreaming.value = true
  const res = await fetch(`/api/projects/${projectId}/creative-sessions/${sessionId}/messages`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'Authorization': `Bearer ${token}` },
    body: JSON.stringify({ content }),
  })
  const reader = res.body!.getReader()
  const decoder = new TextDecoder()
  let assistantContent = ''
  while (true) {
    const { done, value } = await reader.read()
    if (done) break
    const chunk = decoder.decode(value)
    // 解析 SSE data: {...} 格式
    for (const line of chunk.split('\n')) {
      if (!line.startsWith('data: ')) continue
      const event = JSON.parse(line.slice(6))
      if (event.type === 'token') {
        assistantContent += event.content
        // 更新当前 streaming 消息的展示内容
        updateStreamingMessage(assistantContent)
      } else if (event.type === 'done') {
        finalizeStreamingMessage(event.messageId)
        if (event.ready) isReady.value = true
      }
    }
  }
  isStreaming.value = false
}
```

---

## 7. 对话体验设计

### 7.1 引导话术框架

| 阶段 | Agent 问题方向 | 示例 |
|------|--------------|------|
| 破冰 | 开放式询问 | "你今天想规划哪个故事阶段？随便说说你的想法。" |
| 感知意图 | 情感/氛围 | "这部分你希望读者读完后有什么感受？" |
| 锚定原著 | 结合已有内容 | "你提到的冲突，在原著第X卷的XX情节中有类似的处理，你希望延续还是有所突破？" |
| 具体化 | 人物/事件 | "这场冲突的核心人物是谁？" |
| 节奏确认 | 章节预期 | "你大概想用几章来写这段剧情？" |
| 汇总确认 | 输出摘要 | "让我总结一下我们讨论的方向：[摘要]。这符合你的预期吗？" |

### 7.2 防止 Agent 过度主导

系统提示中明确限制：
- Agent 不得直接给出"你应该这样写"的指令式建议
- 每次回复长度控制（≤200字）
- 提供选项时给 2-3 个，不默认推荐某一个

---

## 8. 分阶段实施计划

### Phase 1：核心对话 MVP（预计工作量：3-4天后端 + 2天前端）

后端：
- [ ] 新增 `CreativeSession`、`CreativeSessionMessage` 实体
- [ ] EF Core 迁移（`20260523_AddCreativeSession`）
- [ ] `ILlmClient` 新增 `ChatWithHistoryAsync` + `ChatWithHistoryStreamAsync`（DeepSeek 实现）
- [ ] `CreativeSessionService` 实现（StartSession / SendMessage / Confirm / Cancel）
- [ ] `CreativeSessionsController` 5 个端点
- [ ] 系统提示模板（`CreativeDialogueSystemPrompt.cs`）

前端：
- [ ] `api/creativeSessions.ts` API 封装（含 SSE fetch 工具）
- [ ] `CreativeGuidanceDrawer.vue` + `CreativeGuidanceChat.vue`
- [ ] `outline/index.vue` 加入触发按钮

### Phase 2：体验增强（后续迭代）

- [ ] 流式打字效果 + 自动滚动到最新消息
- [ ] Agent 自动检测 `[[READY_TO_CONFIRM]]` 后给出视觉提示
- [ ] 会话暂停/恢复（进入页面时检查是否有 Active 会话，提示继续）
- [ ] OpenRouter、Venice 客户端补充 `ChatWithHistoryStreamAsync` 实现
- [ ] 原著上下文：通过向量检索注入最相关的原著片段（当前可先用章节/角色摘要代替）

### Phase 3：扩展能力（远期）

- [ ] 支持"章节内容引导"（不只是大纲，也可以引导单章草稿）
- [ ] 会话历史浏览
- [ ] 将对话记录导出为创作笔记

---

## 9. 风险与规避

| 风险 | 规避措施 |
|------|---------|
| LLM 偏离引导轨道，直接输出大纲 | System Prompt 明确禁止，加 output guard 检测 |
| 会话消息过多导致 token 超限 | 设置最大消息数 30，超出时自动总结并截断历史 |
| SSE 断连导致流式消息丢失 | 前端支持断点续传：重新 GET 会话状态，最后一条消息如果没有 `messageId` 则标记为丢失 |
| Confirm 时大纲质量差 | Confirm 调用前向 LLM 发送二次总结请求，确保输出是结构化目标描述 |
| 作者误触确认 | 确认按钮加二次确认对话框 |

---

## 10. 与现有系统的集成点

| 现有组件 | 集成方式 |
|---------|---------|
| `OutlinePlanAgentDefinition` | Confirm 流程最终调用，零改动 |
| `AgentSuggestion` | 结果写入，复用现有状态流转 |
| `triggerOutlinePlan` API | Confirm 内部调用，走 Hangfire 异步 |
| `StoryContextBuilder` | StartSession 时调用，构建系统提示 |
| `suggestions/outline/{id}` | Confirm 完成后前端跳转到此页审核 |
| `AgentProgressHub` (SignalR) | 大纲生成阶段仍使用，Confirm 后的进度通知 |
