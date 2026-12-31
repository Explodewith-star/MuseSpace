# MuseSpace 本轮迭代 round2（2026-12-30，Leo 全权委托，京京负责人）

> 时间 CST。标准：可靠标准、先设计后开发、构建0错误、浏览器用户路径验收、回归。
> 不动正式稿正文、不外传密钥、socket 模型桥改动不进仓库。借鉴：Sudowrite 脑暴启动、
> Novelcrafter Codex 设定演变、NovelAI Lorebook 触发注入、墨灵重写采纳门槛/伏笔临期预警。

## 设计（13:45 CST）
- 新模块不侵入生成管线：确定性纯逻辑 `IterationRound2Logic` + 幂等 schema
  `iteration_round2_v1`（新表 knowledge_entries/blind_reviews/chapter_text_versions，
  chapter_events 加因果三列）+ 统一 API `IterationRound2Controller` + 章节页面板。
- 写操作均需作者显式触发/确认：定稿回写只产待确认台账、段落重写只改草稿并先快照、
  版本回滚先快照当前、重写采纳门槛只给判定不自动替换定稿。
- 正式版指纹基线（24章定稿拼接 sha256，13:45）：e169ca0b…2389d；
  第二案（20章）：8a3d8c23…a48。验收后复核一致。
- 注：仓库 AGENTS.md 旧治理（PM/Codex/Dot）与 Leo 2026-12-30 全权委托京京不一致，
  本轮按 Leo 最新委托执行，文档同步待京京确认后另行处理。

## 逐件完成（CST）
- 13:52 ①知识台账+演变时间线+关键词触发注入：knowledge_entries 表、Confirmed+WriterVisible+
  有效区间+关键词命中才注入（NovelAI Lorebook 式），同 FactKey 演变排序（Novelcrafter Codex 式）。
- 13:52 ②事件因果：chapter_events 加 CauseEventId/CauseText/EffectText，断链预警
  （高重要度/不可逆无起因、悬空引用、因果倒置）。真实数据：正式版 53 条、第二案 20 条预警。
- 13:52 ③盲读评审入产品+重写采纳门槛：blind_reviews 表逐章分数/门槛9；
  采纳判定提升≥0.3 或达门槛才采纳（墨灵门槛式），只判定不自动替换。
- 13:52 ④定稿回写+伏笔临期：回写抽角色出场+状态句→Pending 台账（幂等、作者确认才注入），
  更新 LastAppearanceChapter；伏笔逾期/临期(≤3章)/久埋(≥15章)预警。第二案真实预警 5 条。
- 13:52 ⑤脑暴启动：一段话→项目+默认大纲+主角卡+核心规则+章种子（Sudowrite 式，确定性抽取待确认）。
- 13:52 ⑥上下文可视化+段落局部重写：context-preview 展示触发台账+写手可见规则（真相规则永不注入）；
  段落重写只改草稿、先自动快照、定稿不动。替换文本由作者/作者 agent 提供（未接 LLM 自动重写，如实标注）。
- 13:52 ⑦版本库：chapter_text_versions 快照/段落级 diff/回滚（回滚前自动快照，定稿回滚需二次确认）。
- 13:58 ⑧推送合并：见下。

## 验证（CST）
- 13:50 后端 build 0 错误；13:53 单测工程 build 0 错误；testhost 本机挂起（已知），
  独立 harness 实跑 8/8 PASS（触发/演变/因果/门槛/伏笔/回写/脑暴/diff）。
- 13:55 前端 vue-tsc+vite build 通过；重启 api/web 均 200，迁移 iteration_round2_v1 已应用。
- 13:56 API 全流程实测（脑暴建测试项目→台账→上下文触发→评审→门槛拒绝→回写幂等→
  快照→段落重写→diff 1增1删→回滚→删测试项目）全部通过，测试数据已清理。
- 13:57 浏览器用户路径验收：第二案章节页双面板真实渲染
  「台账0·因果断链20·伏笔预警5·盲读0·快照0」，截图 deploy/frontend-acceptance/16-iteration2-panel.png。
- 13:57 回归：正式版指纹 e169ca0b…2389d、第二案 8a3d8c23…a48 与基线一致；
  repetition 旧接口正常（20 章）。
- 未做/边界：段落重写未接 LLM（作者供替换文本）；台账注入已备好触发清单 API，
  生成管线自动注入未接（防侵入管线，下一轮接 DraftPipeline 时以 context-preview 为准）；
  因果/台账存量数据需作者逐步登记，预警为建议级不阻断。
- 13:59 ⑧本地提交完成：分支 local/round2-20261230 提交 2ec4229（基于 origin/codex-staging df4aa29，
  含 12-30 三件+round2 八件；socket 模型桥与 .storage-id 未入提交，云端工作树保留）。
  推送受阻：本环境无 GitHub 凭据（https 需用户名、ssh 连接重置、gh 未登录），
  待京京用既有推送通道 push 该分支并合并 codex-staging。云端服务已运行新代码，不受影响。
