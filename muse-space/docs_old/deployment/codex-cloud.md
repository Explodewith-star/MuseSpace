# 在独立环境开发 MuseSpace

## 复用已保存的私有环境

在 Codex 新聊天的「位置」中搜索并选中 `MuseSpace`，确认绑定 `Explodewith-star/MuseSpace`。在模型菜单中单独选择 GPT-6.3 Astra。此环境仅创建者可见，其他开发者可按下节准备自己的环境。云环境的保存、发布和启动均不触发生产发布。

新实例的本地分支可能名为 `work`。先比对 `git rev-parse HEAD` 和 GitHub 上目标分支的提交号。需要修改代码时，从确认过的基线创建或切换到本次任务的 `codex/<任务名>` 分支。不要直接向 `main` 推送。在所选分支的仓库根目录运行以下命令。

```bash
set -e
git status --short --branch
git rev-parse HEAD
export MUSESPACE_REPO="$PWD"
source /workspace/.musespace-dev/dotnet-env.sh
export npm_config_cache=/workspace/.musespace-dev/npm-cache
dotnet --version
node --version
python3 --version
if test -f scripts/verify.sh; then
  bash scripts/verify.sh
else
  dotnet restore muse-space/MuseSpace.slnx --source https://api.nuget.org/v3/index.json
  dotnet test muse-space/MuseSpace.slnx --no-restore
  (cd muse-space-web && HUSKY=0 npm ci --no-audit --no-fund && npm run build)
fi
/workspace/.musespace-dev/run --smoke
```

需要持续调试时，在同一终端执行 `/workspace/.musespace-dev/run`，另开终端访问 `http://127.0.0.1:5173/projects`。每次启动都会使用新的临时库，结束进程后测试数据随之丢弃。若 5142 或 5173 已占用，使用空闲实例，保留其他任务的服务。

### 更新配置后复测

私有环境的安装脚本会生成 `dotnet-env.sh` 和 `run`。更新草稿后，在配置实例中实际执行新版安装脚本，再从仓库根目录运行上述命令。检查 `git status --short`，确认测试容器和进程已退出。保存为仅自己可用的环境后，新开一个云任务再次执行上述检查。

如果新实例缺少文件，或者 `run` 只列出 `db|api|web`，请核对所选环境和安装日志，重新检查配置实例内实际写入的启动文件。此时不要启动旧数据库。包含仓库脚本的分支也可以按下文运行隔离测试。

## 准备其他开发环境

在 [Codex Cloud 环境设置](https://chatgpt.com/settings/codex-cloud) 中选择本仓库，权限设为仅本人。参阅[云环境文档](https://learn.chatgpt.com/docs/environments/cloud-environments)设置安装脚本和启动说明。无需生产 SSH、数据库、模型密钥或 GHCR 写入权限。验证脚本尚未合入 main 时，可在 `codex/musespace-release-checks` 分支运行。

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

在可用本机 Docker 的独立 Linux 开发环境，完成构建后运行以下命令。需要 OpenSSL、curl、Python 3.8 或更新版本、两个空闲的回环端口（5142 和 5173）及下载 pgvector 镜像和 EF 工具的网络权限。脚本只使用当前环境的 `/var/run/docker.sock`。确认该套接字没有转发到其他主机。

```bash
bash scripts/cloud-sandbox.sh --smoke
```

CI 连续运行两次上述检查，以覆盖短时间内重启的情况。仓库脚本使用 Linux 监听套接字检测端口，允许复用上次测试留下的 `TIME_WAIT` 连接，遇到仍在监听的服务会直接退出。如果私有环境自带的旧启动器在重跑时报告端口冲突，先检查是否有活跃服务。若仅有 `TIME_WAIT`，可等连接超时再试，或使用已构建分支中的上述脚本。

脚本将 API 构建产物和提示词复制到临时目录，使文件存储与仓库内的 `muse-space/data` 隔离。随后创建只在回环地址发布端口的临时 PostgreSQL 17 + pgvector 容器，随机生成数据库密码和 JWT 密钥，应用迁移并启动 API 与 Vite。它通过 Vite 读取项目页和空列表，创建中文测试项目、章节，写入并读回草稿。测试结束后停止进程并丢弃临时库和临时文件。该检查不使用模型，也不验证浏览器渲染。

要在浏览器中调试，去掉 `--smoke`，在当前环境打开 `http://127.0.0.1:5173/projects`。按 Ctrl+C 停止并丢弃数据。无需把数据库或 API 暴露到公网。没有 Docker 时可只运行构建检查，另配独立 PostgreSQL 进行交互测试。

按[开发快速开始](../GettingStarted.md) 准备一次性 PostgreSQL 数据库，启用 pgvector、pg_trgm 和 uuid-ossp。给 API 设置独立的开发 JWT 随机密钥。执行迁移前核对 `MUSESPACE_CONN` 和 `ConnectionStrings__DefaultConnection` 指向同一个测试库。仅在隔离环境启动 API 和 Vite。通过开发服务器确认项目列表、创建测试项目、手动编写一章和读回保存的内容。真实模型调用需要另行配置限额测试密钥。

## 版本管理

使用 `codex/<任务名>` 分支和独立 Git 作者标识提交。为每个修复保留可复现步骤、测试和提交历史。GitHub 的推送主体仍然是认证账户。开发模型在任务选择器中设置，与网站使用的写作模型相互独立。合并前检查 [发布验收流程](./release-checks.md)。
