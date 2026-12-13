# 本地开发快速开始

从仓库启动 MuseSpace 所需的数据库、API 和网页。网页操作参见[创作入门](WorkflowGuide.md)。

## 1. 准备工具

- .NET 10 SDK。
- Node.js 22.13 或更新的 22.x，或 Node.js 24。前端依赖以 [`package-lock.json`](../../muse-space-web/package-lock.json) 为准。
- PostgreSQL 和 pgvector。下面用 Docker 创建本机开发库。也可以使用已有的专用开发实例。
- 运行 AI 功能时需要可用的模型服务。原著索引还需要 Embedding 服务。

## 2. 启动数据库

以下示例只在本机回环地址开放 PostgreSQL，使用独立的数据库和 Docker 卷。若本机已有服务占用 `5432`，调整映射端口及后续连接串。

```bash
docker run -d --name musespace-postgres -e POSTGRES_USER=musespace -e POSTGRES_PASSWORD=local-dev-password -e POSTGRES_DB=musespace_dev -p 127.0.0.1:5432:5432 -v musespace-postgres-data:/var/lib/postgresql/data pgvector/pgvector:pg17
docker exec musespace-postgres pg_isready -U musespace -d musespace_dev
```

第一次启动时，数据库用户需要有权执行迁移。初始迁移会启用 `vector`、`pg_trgm` 和 `uuid-ossp` 扩展。示例密码仅用于上面的本机开发容器。

## 3. 配置 API

在 `muse-space/src/MuseSpace.Api/appsettings.Development.json` 填入本机配置。此文件已被 Git 忽略。

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Host=127.0.0.1;Port=5432;Database=musespace_dev;Username=musespace;Password=local-dev-password"
  },
  "Auth": {
    "JwtSecret": "REPLACE_WITH_A_RANDOM_SECRET_OF_AT_LEAST_32_CHARACTERS"
  }
}
```

将 JWT 示例替换为随机密钥。**即使只试用游客模式，启动 API 也需要长度至少 32 字符的 `Auth:JwtSecret`。**

按要验证的功能补充配置。凭据填入本机开发配置或 User Secrets。

| 功能 | 配置键 |
| --- | --- |
| 游客首章草稿和其他默认走 DeepSeek 的后台生成 | `DeepSeek:ApiKey`，可按需设置 `DeepSeek:BaseUrl`、`DeepSeek:ModelName`。 |
| 使用 OpenRouter 生成 | `Llm:BaseUrl`、`Llm:ApiKey`、`Llm:ModelName`。登录用户可以在用户菜单保存模型偏好。 |
| 原著向量索引 | `Embedding:ApiKey`。默认向量模型为 `BAAI/bge-m3`，向量维度须与数据库的 1024 维匹配。 |
| 管理员登录 | 已初始化的账号由数据库校验。首次初始化或迁移旧账号时，通过 User Secrets 提供 `Admin:PhoneNumber` 和 `Admin:PasswordHash`，并用现有密码成功登录一次。 |

开发环境可先验证项目、章节和手工定稿导出，再补充模型配置验证 AI 功能。

管理员哈希写入共享数据库后，连接同一数据库的其他实例可以直接用原密码登录。验证迁移成功后，可从本机配置清理这两项旧设置。

## 4. 应用迁移并启动 API

当前项目的 EF Core 包使用 9.0.4。如果尚未安装对应的工具，请先安装。

```bash
dotnet tool install --global dotnet-ef --version 9.0.4
```

只有 .NET 10 运行时时，可用以下环境变量允许 EF 9 工具跨主版本运行。

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
```

Bash 中使用 `export DOTNET_ROLL_FORWARD=Major`。然后从仓库的 `muse-space/` 目录应用迁移并启动 API。

```bash
dotnet ef database update --project src/MuseSpace.Infrastructure --startup-project src/MuseSpace.Api
dotnet run --project src/MuseSpace.Api --launch-profile https
```

迁移会优先使用当前终端的 `MUSESPACE_CONN`，其次读取 API 配置文件。执行迁移前先核对指向的是开发数据库。使用 `https` 启动配置后，API 监听 `https://localhost:7126` 和 `http://localhost:5142`。如果浏览器提示本机 HTTPS 开发证书不受信任，可运行 `dotnet dev-certs https --trust`。

## 5. 启动前端

在另一终端进入 `muse-space-web/`，安装依赖并启动开发服务器。

```bash
npm ci
npm run dev
```

打开 `http://localhost:5173`。Vite 将 `/api` 和 `/hubs` 代理到 API 的 HTTPS 端口。打开项目列表、创建项目并添加章节，即可验证网页与数据库的基础链路。

## 6. 验证和排查

| 目的 | 操作 |
| --- | --- |
| 确认 API 启动 | 开发环境打开 `https://localhost:7126/scalar/v1`，或使用网页端代理访问 `http://localhost:5173/api/projects`。 |
| 查看后台任务 | 开发环境打开 `https://localhost:7126/hangfire`。运行日志见 API 工作目录下的 `logs/app-*.log` 和启动终端。 |
| 运行后端单元测试 | 在 `muse-space/` 执行 `dotnet test MuseSpace.slnx`。 |
| 检查前端类型和生产构建 | 在 `muse-space-web/` 执行 `npm run build`。 |

数据库与部署细节见 [EF Core 迁移规范](EF-MigrationGuide.md) 和[部署文档](deployment/README.md)。
