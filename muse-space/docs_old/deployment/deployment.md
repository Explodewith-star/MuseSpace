# MuseSpace 部署指南

本文用于首次初始化。日常更新请查阅[服务器手册](./server-handbook.md)和[版本核对与发布验收](./release-checks.md)。镜像位于私有 GHCR。生产入口使用 HTTPS，HTTP 仅用于跳转及证书验证。

## 一、构建准备

仓库根目录执行 `bash scripts/verify.sh`。合并到 main 后核对该提交的镜像工作流和两个镜像的完整 SHA 标签。分支验证流程不发布镜像。

## 二、服务器首次初始化（只做一次）

通过腾讯云控制台网页终端连接服务器。

---

### 步骤 1：授予 ubuntu 用户 Docker 权限

```bash
sudo usermod -aG docker $USER
newgrp docker
docker version   # 能看到版本号即成功
```

> ⚠️ 退出重新登录后如果又报 permission denied，重新执行 `newgrp docker`。

---

### 步骤 2：拉取代码

> ⚠️ 必须用 HTTPS 克隆，不要用 SSH（服务器未配 GitHub SSH 密钥，会卡住）。

```bash
git clone https://github.com/Explodewith-star/MuseSpace.git ~/musespace/code
cd ~/musespace/code/muse-space/deployment
```

如果之前用 SSH 克隆了，改成 HTTPS：

```bash
cd ~/musespace/code
git remote set-url origin https://github.com/Explodewith-star/MuseSpace.git
```

---

### 步骤 3：创建生产环境配置文件

```bash
cp .env.example .env
nano .env
```

**将 `.env` 内容替换为以下完整配置（把 `YOUR_*` 换成真实值）：**

```
# GitHub 用户名（全小写）
GITHUB_USERNAME=explodewith-star

# ⚠️ 密码末尾不要有 "." 等特殊字符紧接 ";"，否则会被截断
DB_CONNECTION_STRING=Host=152.136.11.140;Port=6286;Database=musespace_dev;Username=msadmin;Password=YOUR_DB_PASSWORD;Pooling=true;Minimum Pool Size=1;Maximum Pool Size=20;

# OpenRouter LLM（主渠道）
LLM_BASE_URL=https://openrouter.ai/api/v1
LLM_API_KEY=YOUR_OPENROUTER_API_KEY
LLM_MODEL_NAME=z-ai/glm-4.5-air:free

# DeepSeek LLM（备用渠道）
DEEPSEEK_API_KEY=YOUR_DEEPSEEK_API_KEY

# SiliconFlow 向量化（Embedding）
EMBEDDING_API_KEY=YOUR_SILICONFLOW_API_KEY

# ── 认证配置（必须填，否则后端 fail-fast 拒绝启动）──────────────────────────
# JWT 密钥：≥32 字符随机字符串
# 在服务器上执行 openssl rand -base64 48 可生成一个
AUTH_JWT_SECRET=YOUR_RANDOM_32PLUS_CHAR_SECRET
AUTH_USER_TOKEN_EXPIRY_DAYS=7
AUTH_ADMIN_TOKEN_EXPIRY_HOURS=24

# ── 管理员账号（仅首次初始化或迁移旧账号时填写）────────────────────────────────
ADMIN_PHONE_NUMBER=
ADMIN_PASSWORD_HASH=
```

**nano 操作：**`Ctrl+O` → 回车（保存）→ `Ctrl+X`（退出）

---

#### 首次初始化或迁移管理员账号

1. 部署更新前，按[数据库迁移说明](#七数据库迁移说明)为目标数据库应用 `AddUserPasswordHash` 迁移。
2. 在负责迁移的实例中保留已有的 `ADMIN_PHONE_NUMBER` 和 `ADMIN_PASSWORD_HASH`。新环境可离线生成 BCrypt 哈希后提供这两项。在 Compose 的 `.env` 中使用单引号包裹哈希，保留其中的 `$` 字符。
3. 启动服务，在网页输入管理员手机号，按提示输入原密码。成功登录后，哈希写入数据库，已有账号保留原用户 ID。
4. 删除实例配置中的两项旧设置，重建 API 容器并再次登录验证。连接同一个数据库的实例会使用这份数据库记录。`AUTH_JWT_SECRET` 仍按部署配置提供。

---

### 步骤 4　准备入口

按[服务器手册](./server-handbook.md)配置 HTTP 证书验证和 HTTPS 入口。数据库和内部服务无需对外公开。

### 步骤 5　登录私有镜像仓库

用具备 `read:packages` 的部署账户在服务器交互式执行 `docker login ghcr.io`。按提示输入凭据，勿写入命令行、仓库或日志。

### 步骤 6　首次启动

确认生产配置已经补齐，Git 检出与目标版本匹配，两个镜像都可用。将目标 main 的完整提交号放入 `SHA` 后，在服务器执行。

```bash
(
  set -euo pipefail
  cd ~/musespace/code/muse-space/deployment
  [[ "$SHA" =~ ^[0-9a-f]{40}$ ]]
  test "$(git rev-parse HEAD)" = "$SHA"
  for service in api web; do
    image="ghcr.io/explodewith-star/musespace-$service"
    docker pull "$image:$SHA"
    test "$(docker image inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$image:$SHA")" = "$SHA"
    docker image tag "$image:$SHA" "$image:latest"
  done
  docker compose up -d --no-build --pull never api web
)
```

### 步骤 7　完成验收

执行[服务器手册第 4 节](./server-handbook.md)的版本核对与 HTTPS 验证。检查证书、项目接口以及浏览器中的实际项目页。

## 三、日常更新部署

按[版本核对与发布验收](./release-checks.md)核对运行版本、收集回退信息。禁止把未核对的 latest 直接部署到生产环境。

### 有新环境变量时

在仓库根目录比较当前部署版本和新版本的 `muse-space/deployment/docker-compose.yml` 及 `.env.example`。新增变量先在服务器私有配置中补齐，检查新旧配置兼容性，随后按手册切换。不要在日志或工单中复制配置值。

---

## 四、常用运维命令

```bash
cd ~/musespace/code/muse-space/deployment

# 查看容器状态
docker compose ps

# 查看实时日志（Ctrl+C 退出）
docker compose logs -f

# 只看后端日志（最近 50 行）
docker compose logs api --tail=50

# 重启所有服务
docker compose restart

# 停止所有服务
docker compose down

# 只检查配置存在性，不输出连接串
docker exec musespace-api sh -c 'test -n "$ConnectionStrings__DefaultConnection"'
```

---

## 五、常见错误处理

| 错误信息 | 原因 | 解决方法 |
|---|---|---|
| `permission denied while trying to connect to Docker daemon` | ubuntu 用户没有 Docker 权限 | `newgrp docker`，或重新登录 |
| `context deadline exceeded` 拉取镜像时 | 旧 docker-compose.yml 还在用 Docker Hub | 核对目标提交、网络和仓库授权 |
| `unauthorized` / `denied` 拉取 ghcr.io | ghcr.io 包是私有的，未登录 | `docker login ghcr.io` 或把包设为 Public |
| `no such manifest` | ghcr.io 上还没有镜像 | 等 GitHub Actions 构建完成（绿色 ✅）再 pull |
| `invalid reference format` | `.env` 中 `GITHUB_USERNAME` 为空 | `nano .env` 确认 `GITHUB_USERNAME=explodewith-star` |
| `no configuration file provided` | 在错误目录执行了 docker compose | `cd ~/musespace/code/muse-space/deployment` |
| `password authentication failed` | 密码末尾特殊字符被截断 | `docker exec musespace-api printenv ConnectionStrings__DefaultConnection` 核对密码 |
| 容器启动后立即退出 | 程序启动报错（如 JwtSecret 未配置） | `docker compose logs api` 查看详细错误 |
| 后端拒绝启动，日志报 `JWT secret` | `AUTH_JWT_SECRET` 未填或长度 < 32 | `nano .env` 补充 `AUTH_JWT_SECRET`，重启 |
| `port is already allocated` | 80 端口被占用 | `sudo lsof -i:80` 找到进程后停止 |
| 接口 500，无明显报错 | DI 注册缺失 | `docker compose logs api` 查找 Exception 行 |

---

## 六、架构说明

```
浏览器
  │
  ▼ :443（HTTPS）
[Nginx 容器]  musespace-web
  ├── /        → 返回 Vue 前端静态文件
  └── /api/**  → 反向代理到后端（容器内网）
                    │
                    ▼ :8080（内部，不对外暴露）
              [.NET API 容器]  musespace-api
                    │
                    ▼ :6286
              [PostgreSQL]  musespace_db（独立 docker-compose，~/musespace/infra/）
```

Web 将 `/api/` 和 `/hubs/` 转发给 API。HTTP 入口负责跳转及证书验证。用生产 HTTPS 地址验证接口，不要把内部端口作为公网健康检查入口。

---

## 七、数据库迁移说明

开发和测试使用专用数据库，参见[开发快速开始](../GettingStarted.md)和[迁移规范](../EF-MigrationGuide.md)。执行迁移前核对 `MUSESPACE_CONN` 和运行时连接串的目标。生产迁移需要备份和兼容性评估，重建容器不能回滚数据。

---

## 八、踩坑记录

| # | 问题现象 | 根本原因 | 解决方案 |
|---|---|---|---|
| 1 | `docker compose pull` 超时 | 腾讯云大陆服务器无法访问 Docker Hub | 改用 ghcr.io |
| 2 | GitHub Actions 报 `repository name must be lowercase` | `github.repository_owner` 含大写 | workflow 已用 `tr` 转小写，无需手动处理 |
| 3 | `docker compose pull` 还是走 Docker Hub | 服务器 docker-compose.yml 是旧版本 | 核对服务器配置与目标 SHA 一致 |
| 4 | `unauthorized` 拉取 ghcr.io | 包默认私有 | 创建 PAT 登录，或把包设为 Public |
| 5 | `.env` 里 `GITHUB_USERNAME` 未生效 | 旧 `.env` 还是 `DOCKERHUB_USERNAME` | nano 重新编辑 |
| 6 | `password authentication failed` | 密码末尾 `.` 紧接 `;` 被截断 | 去掉密码末尾的 `.` |
| 7 | `role "postgres" does not exist` | 超级用户是 `msadmin` 不是 `postgres` | 用 `psql -U msadmin` 进入 |
| 8 | `git pull` 卡住 | SSH 克隆但未配 SSH 密钥 | `git remote set-url origin https://...` |
| 9 | `no configuration file provided` | 在错误目录执行 docker compose | `cd ~/musespace/code/muse-space/deployment` |
| 10 | `/api/llm-provider` 返回 500 | DI 注册缺失 | 在 `ServiceCollectionExtensions.cs` 补全注册 |
| 11 | 草稿生成 500，日志报 `/app/logs/generations` 权限拒绝 | 宿主机挂载目录由 root 创建，容器 app 用户无写权限 | 已彻底移除 JSON 文件写入，改为 Serilog 日志 |
| 12 | GitHub Actions 前端构建失败，`npm ci` exit code 1 | Dockerfile 用 `node:24-alpine` 与本地 npm 生成的 lockfile 不兼容 | Dockerfile 改为 `node:22-alpine`（LTS），重新生成 package-lock.json |
| 13 | `dotnet ef` 命令需要手动设 `$env:MUSESPACE_CONN` | `DesignTimeDbContextFactory` 只读环境变量，不读 appsettings | 已修复：Factory 自动回退读 appsettings.Development.json |
