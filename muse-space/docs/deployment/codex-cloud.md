# 在独立环境开发 MuseSpace

## 环境准备

在 [Codex Cloud 环境设置](https://learn.chatgpt.com/docs/environments/cloud-environments) 中选择本仓库，权限设为仅本人。环境准备脚本可读取代码和依赖，无需生产 SSH、数据库、模型密钥或 GHCR 写入权限。确认环境检出了包含验证脚本的分支。脚本尚未合入 main 时，在当前分支运行，避免默认分支缺少文件。

安装 .NET 10 正式版 SDK、Node.js 22.13 以上的 22.x 或 24.x、Python 3、Git 和 Bash。允许访问 NuGet、npm 和 GitHub 的依赖下载地址。根目录的 `global.json` 会选择已安装的 .NET 10 SDK，不会下载 SDK。

从仓库根目录运行以下命令。

```bash
git status --short --branch
dotnet --version
node --version
python3 --version
bash scripts/verify.sh
```

脚本执行发布核对单测、.NET 依赖还原和后端测试、API Release 编译、前端干净安装、类型检查和生产构建。它不会连接生产机或启动数据库。环境发布前记录实际工具版本、提交号和测试结果。随后在新建的云端任务中复跑，确认配置可复用。GitHub Actions 结果仅证明该运行器的构建状态。

## 交互测试

在可用本机 Docker 的独立 Linux 开发环境，完成构建后运行以下命令。需要 OpenSSL、curl、Python 3、两个空闲的回环端口（5142 和 5173）及下载 pgvector 镜像和 EF 工具的网络权限。Docker 必须位于当前开发环境，不能指向生产守护进程。

```bash
bash scripts/cloud-sandbox.sh --smoke
```

脚本创建只在回环地址发布端口的临时 PostgreSQL 17 + pgvector 容器，随机生成数据库密码和 JWT 密钥，应用迁移并启动 API 与 Vite。它通过 Vite 读取项目页和空列表，创建中文测试项目、章节，写入并读回草稿。测试结束后停止进程并丢弃临时库。该检查不使用模型，也不验证浏览器渲染。

要在浏览器中调试，去掉 `--smoke`，在当前环境打开 `http://127.0.0.1:5173/projects`。按 Ctrl+C 停止并丢弃数据。无需把数据库或 API 暴露到公网。没有 Docker 时可只运行构建检查，另配独立 PostgreSQL 进行交互测试。

按[开发快速开始](../GettingStarted.md) 准备一次性 PostgreSQL 数据库，启用 pgvector、pg_trgm 和 uuid-ossp。给 API 设置独立的开发 JWT 随机密钥。执行迁移前核对 `MUSESPACE_CONN` 和 `ConnectionStrings__DefaultConnection` 指向同一个测试库。仅在隔离环境启动 API 和 Vite。通过开发服务器确认项目列表、创建测试项目、手动编写一章和读回保存的内容。真实模型调用需要另行配置限额测试密钥。

## 版本管理

使用 `codex/<任务名>` 分支和独立 Git 作者标识提交。为每个修复保留可复现步骤、测试和提交历史。GitHub 的推送主体仍然是认证账户。开发模型在任务选择器中设置，与网站使用的写作模型相互独立。合并前检查 [发布验收流程](./release-checks.md)。
