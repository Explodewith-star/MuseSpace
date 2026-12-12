# 部署与服务器文档

先用 [版本核对与发布验收](./release-checks.md) 判断生产环境运行的是哪个提交。分支验证、推送镜像、切换生产容器是三个独立步骤。当前仓库没有自动切换容器的工作流。

| 文档 | 说明 |
|---|---|
| [release-checks.md](./release-checks.md) | 分支与 PR 检查、线上版本对照、发布和回退验收 |
| [codex-cloud.md](./codex-cloud.md) | 独立开发环境、构建入口和测试数据隔离 |
| [server-handbook.md](./server-handbook.md) | 服务器信息、目录结构、手动发布、网络和排查 |
| [deployment.md](./deployment.md) | 早期的首次部署指南（GitHub Actions + ghcr.io），部分内容已过时，以手册为准 |
| [deployment-ssh.md](./deployment-ssh.md) | 备选方案：本地构建镜像，经 SSH 直传服务器（未采用） |
| [../pg/创建pg数据库.md](../pg/创建pg数据库.md) | PostgreSQL 数据库初始化 |
| [../memory/MuseSpace-远程部署方案.md](../memory/MuseSpace-远程部署方案.md) | 早期的远程部署规划（偏设计，与现状不完全一致） |
| [../.env.cloud.example](../.env.cloud.example) | 本机私有配置模板（SSH / 代理订阅 / 推送 Token），真实文件 `.env.cloud` 不入库 |

部署相关的**配置文件**（`Dockerfile`、`docker-compose.yml`、`.env.example`）在 [muse-space/deployment/](../../deployment/)，文档统一放在本目录。
