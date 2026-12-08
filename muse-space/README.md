# MuseSpace 后端

[English](README.en.md)

MuseSpace 后端运行于 ASP.NET Core .NET 10，负责项目和章节管理、模型调用、故事上下文装配和后台任务。PostgreSQL 保存业务数据和 Hangfire 任务，pgvector 支持原著向量检索，SignalR 推送进度。

## 开发入口

- [本地开发快速开始](docs/GettingStarted.md)列出了数据库初始化、JWT、模型配置和启动步骤。
- [章节草稿 API 与排查](docs/plan/RE/02-DraftGenerationUserGuide.md)说明章节生成、修改、采用和批量任务接口。
- [EF Core 迁移使用规范](docs/EF-MigrationGuide.md)说明迁移的生成、检查与应用。
- [创作入门](docs/WorkflowGuide.md)按网页操作介绍完整创作流程。

## 代码结构

| 目录 | 职责 |
| --- | --- |
| [`MuseSpace.Api`](src/MuseSpace.Api) | HTTP 控制器、鉴权、服务注册、SignalR 和 Hangfire 主机。 |
| [`MuseSpace.Application`](src/MuseSpace.Application) | 应用服务、工作流契约和仓储等接口。 |
| [`MuseSpace.Domain`](src/MuseSpace.Domain) | 项目、大纲、章节、角色和故事记忆等领域实体。 |
| [`MuseSpace.Infrastructure`](src/MuseSpace.Infrastructure) | EF Core、模型客户端、文件存储、后台 Job 和草稿管道。 |
| [`MuseSpace.Contracts`](src/MuseSpace.Contracts) | API 请求与响应结构。 |
| [`tests/MuseSpace.UnitTests`](tests/MuseSpace.UnitTests) | 单元测试。 |

启动与服务注册从 [`Program.cs`](src/MuseSpace.Api/Program.cs) 和 [`ServiceCollectionExtensions.cs`](src/MuseSpace.Api/Extensions/ServiceCollectionExtensions.cs) 开始。网页的章节生成进入 [`ChapterDraftJob`](src/MuseSpace.Infrastructure/Jobs/ChapterDraftJob.cs)，再运行 [`DraftPipeline`](src/MuseSpace.Infrastructure/Drafting/DraftPipeline.cs)。场景 API `POST /api/draft/scene` 仍由 [`DraftController`](src/MuseSpace.Api/Controllers/DraftController.cs) 提供。

## 许可证

本项目仅供学习交流使用。见 [LICENSE](LICENSE)。
