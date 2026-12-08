# 章节草稿 API 与排查

网页操作见[创作入门](../../WorkflowGuide.md)。本文面向需要调用章节 API 或排查后端任务的开发者。请求示例中的 `{projectId}`、`{chapterId}`、`{runId}` 为实际 GUID。

## 单章生成和修改

1. 创建章节并填写本章目标 `goal`。写作计划里的冲突、情感曲线、关键角色和必中要点可手工填写，也可以提交 `POST /api/projects/{projectId}/chapters/{chapterId}/auto-plan`。自动规划与草稿生成分别入队，等计划任务完成后再生成。
2. 提交 `POST /api/projects/{projectId}/chapters/{chapterId}/generate-draft`。原创章节可以发送 `{}`。可以传 `referenceText`、`referenceFocus` 和 `referenceStrength` 为本次生成提供参考。
3. 用 `GET /api/projects/{projectId}/chapters/{chapterId}` 查看章节正文，或在网页等章节草稿任务的成功或失败事件。提交响应里的 `success: true` 表示任务已入队。对于已有草稿的重新生成，原有状态和正文可能仍可读取，应结合本次任务事件确认结果。
4. 修改草稿使用 `POST /api/projects/{projectId}/chapters/{chapterId}/revise-draft`，传入 `instruction`，可选 `selectedPassage`。

创作模式与正典偏离策略以大纲的 `mode` 和 `divergencePolicy` 为准。原著 ID、范围和番外主题优先来自大纲，生成请求中的相应字段可作后备。原著片段步骤由大纲的衍生模式启用。完整配置入口见[原著导入与续写](../../user/原著导入与续写.md)。

### 查询结果

章节 API 的 `status` 是整数。常用值为 `0`（计划中）、`1`（草稿中）、`3`（已定稿）、`4`（草稿待复核）。`draftText` 和 `finalText` 提供正文，`summary` 是章纲概要，详情响应的 `draftSummary` 来自草稿正文。

草稿未通过语义校验时，任务会报告失败并保留原草稿。章节原本没有草稿时会显示草稿待复核。检查本章目标、出场角色、时间边界、上一章衔接和信息揭示范围后重新生成。模型调用或契约校验出错时，查看任务失败信息。

字段以 [`ChapterResponse`](../../../src/MuseSpace.Contracts/Chapters/ChapterResponse.cs)、[`GenerateChapterDraftRequest`](../../../src/MuseSpace.Contracts/Chapters/GenerateChapterDraftRequest.cs) 和 [`ContractBuilder`](../../../src/MuseSpace.Infrastructure/Drafting/ContractBuilder.cs) 为准。

## 采用草稿与导出

调用 `POST /api/projects/{projectId}/chapters/{chapterId}/adopt-draft`，默认无需覆盖参数。定稿已有内容时接口返回 HTTP 409，响应 `data` 包含 `previousFinalLength` 和 `draftLength`。作者明确确认后，以 `{"overrideExisting":true}` 重试。成功后草稿保留，章节进入已定稿状态。

导出使用 `GET /api/projects/{projectId}/export`。可传 `format=md` 或 `format=txt`、`storyOutlineId`、`from` 和 `to`，也可传 `chapterId` 导出指定章节。默认 `onlyFinal=true`，只选取已定稿且定稿正文非空的章节。需要草稿作为后备时同时传 `onlyFinal=false&includeDraft=true`。

## 批量草稿

`POST /api/projects/{projectId}/chapters/batch-generate-draft`

```json
{
  "storyOutlineId": "00000000-0000-0000-0000-000000000000",
  "fromNumber": 1,
  "toNumber": 5,
  "skipChaptersWithDraft": true,
  "autoFillPlan": true
}
```

将示例 ID 替换为目标大纲 ID。省略该字段时使用默认大纲。起止章号包含在范围内，单批最多 10 章。同一大纲存在活动批次时提交会返回 409。开启自动填充后，系统会为整组写作计划字段为空的章节尝试补齐计划。

- 查询进度使用 `GET /api/projects/{projectId}/chapter-batch-runs/{runId}`，可查看成功、跳过、失败计数和逐章阶段。
- 停止批次使用 `POST /api/projects/{projectId}/chapter-batch-runs/{runId}/cancel`。已落库的正文会保留，正在进行的模型调用可能先完成。
- 网页 **创作** 页的批量面板提供相同的运行反馈。排查异常保留任务信息，刷新章节列表确认实际落库结果。
- 若 Hangfire 作业已结束而批次仍显示 `Running`，用批次 ID 核对逐章状态、最后心跳和实际草稿，再确定哪些章节需要继续执行。

## 后端排查

`ChapterDraftJob` 会构建章节契约，按顺序加载角色、时间线、规则、衔接、事实和适用的原著片段，接着编译 Prompt、生成、校验、按需修复及校正摘要，最后持久化草稿。

1. 在开发环境的 `/hangfire` 查询入队和运行情况，同时检查 API 的 Serilog 输出。日志中可按 `[ChapterDraft]`、`Pipeline`、`SemanticJudge` 和章节 ID 对照具体步骤。
2. 成功的章节生成会写入 `generation_records`，其中可查模型、耗时和输入输出预览。任务失败信息从任务记录和 API 日志获取。
3. 草稿保存后，事件、事实、伏笔和一致性检查可能继续执行。任务耗时取决于队列、模型、上下文和修复次数。
