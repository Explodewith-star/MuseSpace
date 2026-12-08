# 部署与服务器文档

| 文档 | 说明 |
|---|---|
| **[server-handbook.md](./server-handbook.md)** | ★ **服务器对接手册（先看这个）**：服务器信息、凭据存放、目录结构、发布流程、代理加速、排查速查表 |
| [deployment.md](./deployment.md) | 早期的首次部署指南（GitHub Actions + ghcr.io），部分内容已过时，以手册为准 |
| [deployment-ssh.md](./deployment-ssh.md) | 备选方案：本地构建镜像，经 SSH 直传服务器（未采用） |
| [../pg/创建pg数据库.md](../pg/创建pg数据库.md) | PostgreSQL 数据库初始化 |
| [../memory/MuseSpace-远程部署方案.md](../memory/MuseSpace-远程部署方案.md) | 早期的远程部署规划（偏设计，与现状不完全一致） |
| [../.env.cloud.example](../.env.cloud.example) | 本机私有配置模板（SSH / 代理订阅 / 推送 Token），真实文件 `.env.cloud` 不入库 |

部署相关的**配置文件**（`Dockerfile`、`docker-compose.yml`、`.env.example`）在 [muse-space/deployment/](../../deployment/)，文档统一放在本目录。
