# MuseSpace 文档索引

## 网页使用

- [创作入门](WorkflowGuide.md) — 从创建项目到导出第一章。
- [项目、大纲与创作资料](user/项目大纲与创作资料.md) — 了解章节、角色池、设定和故事记忆如何组织。
- [原著导入与续写](user/原著导入与续写.md) — 上传索引、审核资料和开始衍生创作。
- [任务进度与常见问题](user/任务进度与常见问题.md) — 查看进度、批量生成、重试与导出。

## 研发与验收

- [百万字长篇小说生成目标](plan/百万字长篇小说生成目标.md) — 终局目标、分阶段验证与整书质量评估。
- [研发与产品验收流程](研发与产品验收流程.md) — 从问题复现、工程验证到真实创作体验、迭代和发布复验。
- [阶段验收记录模板](plan/阶段验收记录模板.md) — 记录质量基线、每轮问题、修复证据和阶段结论。

## 本地开发

- [本地开发快速开始](GettingStarted.md) — 准备数据库、运行迁移并启动前后端。
- [Codex 开发环境](deployment/codex-cloud.md) — 隔离开发、验证和分支协作。
- [前端开发规范](../../muse-space-web/docs/frontend-guide.md) — 组件、样式和 API 封装约定。
- [章节草稿 API 与排查](plan/RE/02-DraftGenerationUserGuide.md) — 生成、修改、定稿、导出和批量任务接口。
- [EF Core 迁移规范](EF-MigrationGuide.md) — 数据库迁移的生成、检查和应用。
- [Prompt 模板规范](PromptConvention.md) — Prompt 文件的结构与命名约定。

## 部署

- [deployment/README.md](deployment/README.md) — 部署与服务器文档总览
- [版本核对与发布验收](deployment/release-checks.md) — 分开验证构建、运行版本和线上功能。
- [deployment/server-handbook.md](deployment/server-handbook.md) — ★ 服务器对接手册（服务器信息、发布流程、代理加速、排查）
- [deployment/deployment.md](deployment/deployment.md) — 首次部署指南（GitHub Actions + ghcr.io）
- [deployment/deployment-ssh.md](deployment/deployment-ssh.md) — SSH 直推部署方案（备选）

## 开发计划与历史设计

- [创作模块重构实施方案](plan/重构计划/创作模块重构实施方案.md) — 当前创作模块方案、实施顺序及上线门槛。
- [创作计划索引](plan/README.md) — 实施资料、评估样例和历史设计。
- [旧阶段计划与设计归档](plan/archive/README.md)
- 早期项目计划：[总体开发路线](DevelopmentPlan.md)、[第二阶段](Phase2-Plan.md)、[第三阶段](Phase3-Plan.md)。

## 记忆系统设计

- [memory/](memory/) — 记忆层方案
  - [初级记忆方案的实现.md](memory/初级记忆方案的实现.md)
  - [记忆层实行计划.md](memory/MuseSpace-记忆层实行计划.md)
  - [记忆层实行计划 V2.md](memory/MuseSpace-记忆层实行计划_Version2.md)
  - [记忆层精简 Plan.md](memory/MuseSpace-记忆层实行计划精简plan.md)
  - [修改建议.md](memory/修改建议.md)
  - [本地双电脑切换开发方案.md](memory/MuseSpace-本地双电脑切换开发方案.md)
  - [远程部署方案.md](memory/MuseSpace-远程部署方案.md)

## 导出与资产化

- [原著导入优化实现记录](导入作品与优化.md)
- [exportPlan/](exportPlan/) — 导入资产化与大纲设计
  - [导入资产化与大纲章节一体化实现方案.md](exportPlan/MuseSpace-导入资产化与大纲章节一体化实现方案.md)
  - [导入资产与大纲设计具体实现计划.md](exportPlan/MuseSpace-导入资产与大纲设计具体实现计划.md)
  - [资产提取与大纲一体化分阶段实施计划.md](exportPlan/资产提取与大纲一体化-分阶段实施计划.md)
  - [千章级长篇大纲与长期创作设计方案.md](exportPlan/MuseSpace-千章级长篇大纲与长期创作设计方案.md)

## 基础设施

- [pg/创建pg数据库.md](pg/创建pg数据库.md) — PostgreSQL 数据库初始化
