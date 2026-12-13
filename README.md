# MuseSpace

MuseSpace 是面向小说创作者的 AI 工作台。从项目设定和大纲出发，可以规划章节、生成草稿、修改定稿，并将章节导出为 Markdown 或纯文本。创作时可使用角色、世界观、文风、已发生的事件和需要延续的伏笔，也可导入原著用于续写、番外和扩写改写。

长期目标是让作者使用 MuseSpace 从开篇到完结，持续生成一部百万字级长篇小说。详见[百万字长篇小说生成目标](muse-space/docs/00-项目总览/项目愿景与最终目标.md)与验证计划。

## 从这里开始

| 我想做什么 | 阅读 |
| --- | --- |
| 在网页上完成第一章 | [创作入门](muse-space/docs/14-用户使用文档/快速开始.md) |
| 导入小说并继续创作 | [原著导入与续写](muse-space/docs/14-用户使用文档/原著导入与续写.md) |
| 了解大纲、角色和故事记忆如何组织 | [项目、大纲与创作资料](muse-space/docs/14-用户使用文档/项目大纲与创作资料.md) |
| 查看任务进度、处理失败或解决导出问题 | [任务进度与常见问题](muse-space/docs/14-用户使用文档/任务进度与常见问题.md) |
| 开发功能、修复问题与验收产品 | [研发与产品验收流程](muse-space/docs/05-研发工作规范/研发与产品验收流程.md) |
| 在本机运行项目 | [本地开发快速开始](muse-space/docs/12-部署与运维/本地开发环境.md) |
| 部署或更新服务 | [部署文档](muse-space/docs/12-部署与运维/部署资料索引.md) |

## 项目结构

- [`muse-space-web/`](muse-space-web/README.md) 使用 Vue 3、TypeScript、Vite 和 Pinia。创作页面通过 HTTP API 提交操作，通过 SignalR 接收任务和导入进度。
- [`muse-space/`](muse-space/README.md) 使用 ASP.NET Core .NET 10。PostgreSQL 存储业务数据和 Hangfire 任务，pgvector 存储原著向量，原文文件保存在文件系统。
- 章节草稿由 `DraftPipeline` 组装上下文、调用模型、验证并保存。章节操作示例见[章节草稿 API 与排查](muse-space/docs/02-技术架构/章节草稿接口与排查.md)。

其余开发、迁移和历史设计文档见[文档索引](muse-space/docs/README.md)。

## 许可证

本项目仅供学习交流使用。后端目录附有[许可证文件](muse-space/LICENSE)。
