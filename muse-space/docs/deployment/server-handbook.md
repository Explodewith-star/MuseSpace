# MuseSpace 服务器对接手册

> 最后更新：2026-12-08。这是**服务器现状的唯一事实来源**；与 [deployment.md](./deployment.md) 等早期文档有出入时，以本文为准。
>
> 本文只写结构、命令和约定，**不含任何密码 / Token**。凭据存放位置见 [第 2 节](#2-凭据存放位置)。

---

## 1. 一眼看懂

| 项目 | 内容 |
|---|---|
| 服务器 | 腾讯云 CVM，`152.136.11.140`，Ubuntu 24.04，x86_64，主机名 `VM-0-14-ubuntu` |
| 登录 | `ssh ubuntu@152.136.11.140`（**密码登录**，未配置免密密钥） |
| 访问地址 | `http://152.136.11.140`（80 端口，前端 Nginx 容器，`/api` 反代到后端） |
| 代码仓库 | `https://github.com/Explodewith-star/MuseSpace`（服务器用 **HTTPS** 克隆，公开仓库，拉代码无需凭据） |
| 镜像仓库 | `ghcr.io/explodewith-star/musespace-api`、`musespace-web`（**私有**，服务器必须登录才能拉） |
| 构建方式 | push 到 `main` → GitHub Actions 构建并推送镜像。**CI 不会自动部署**，服务器要手动更新 |
| 国内网络 | 服务器直连 ghcr.io 极慢（约 60KB/s），**已部署代理加速，见 [第 5 节](#5-代理加速重点)** |

```
本地 git push ──► GitHub Actions 构建镜像 ──► ghcr.io (私有)
                                                  │
        服务器（经代理拉取）◄──────────────────────┘
        ~/musespace/code/muse-space/deployment
        ├─ musespace-api  (:8080，仅容器网络内部)
        └─ musespace-web  (:80 对外)
                 │
                 └──► PostgreSQL musespace_dev（见第 6 节）
```

---

## 2. 凭据存放位置

所有凭据都**不进仓库**。

| 凭据 | 存放位置 | 用途 |
|---|---|---|
| SSH 账号密码、代理订阅链接、GitHub 推送 Token | 本机 `muse-space/docs/.env.cloud`（已被 `.gitignore` 忽略）；模板见 [.env.cloud.example](../.env.cloud.example) | 登录服务器 / 配置代理 / 推送代码 |
| 服务器运行配置（数据库连接串、LLM Key、JWT 密钥等） | 服务器 `~/musespace/code/muse-space/deployment/.env`（权限 600，已被忽略） | `docker compose` 读取 |
| 服务器拉取 ghcr 镜像的 Token | 服务器 `~/.docker/config.json` | `docker login ghcr.io` 保存 |

### GitHub Token 清单

| 名称 | 类型 / 权限 | 位置 | 有效期 |
|---|---|---|---|
| `musespace-git-push` | fine-grained，仅 `MuseSpace` 仓库的 Contents + Workflows 读写 | 本机 `.env.cloud` 的 `GITHUB_PUSH_TOKEN` | 无过期，泄露后需手动删除 |
| `musespace-server-ghcr-pull` | classic，仅 `read:packages` | 服务器 `~/.docker/config.json` | **2027-01-07 到期** |

**服务器拉镜像 Token 续期**（报 `denied` 时必做）：在 GitHub → Settings → Developer settings → Tokens (classic) 新建仅勾选 `read:packages` 的 Token，然后在服务器执行：

```bash
echo '<新Token>' | docker login ghcr.io -u explodewith-star --password-stdin
```

---

## 3. 服务器目录结构

Git 仓库根目录是 `~/musespace/code`，与本地仓库结构一致。

```
~/musespace/
├── code/                          # git 仓库根（git pull 在这里执行）
│   ├── muse-space/
│   │   └── deployment/            # ★ 部署目录，docker compose 命令都在这里执行
│   │       ├── docker-compose.yml
│   │       ├── .env               # 运行配置（仅服务器，不入库）
│   │       └── logs/              # 后端日志（root 属主，清理需 sudo）
│   └── muse-space-web/
├── backup-<时间戳>/               # 2026-12-08 迁移前的旧部署目录备份，确认无误后可删
~/mihomo/                          # 代理程序与配置（见第 5 节）
```

> 旧结构 `~/musespace/code/muse-space/muse-space/`（手工放置、未纳入 git）已于 2026-12-08 废弃并删除。

### Docker 资源

| 资源 | 名称 |
|---|---|
| 容器 | `musespace-api`、`musespace-web` |
| 数据卷 | `muse-space_musespace-data`（挂载到容器 `/data`，存放导入的原著文件，**不可丢**） |
| 网络 | `muse-space_musespace-net` |

> ⚠️ **项目名必须是 `muse-space`**。数据卷名由 Compose 项目名决定，`deployment/.env` 里已设 `COMPOSE_PROJECT_NAME=muse-space`。如果删掉这行，在 `deployment/` 目录下执行 compose 会变成项目 `deployment`，创建一个**新的空数据卷**，原著文件看起来就"丢了"。

### 同机其他服务（不要动）

这台机器上还跑着与 MuseSpace 无关的容器：`nexus-ci-stage-postgres-1`、`nexus-ci-stage-redis-1`、`nexus-ci-controller-1`（Jenkins）、`nexus-data-postgres-1`、`nexus-data-redis-1`。Docker 守护进程未开启 `live-restore`，**重启 Docker 会让它们全部短暂中断**，所以我们没有给 Docker 配代理，见 [第 5 节](#5-代理加速重点)。

---

## 4. 日常发布流程（最常用）

### 4.1 本机

1. 本地确认能构建：后端 `dotnet build`，前端在 `muse-space-web` 下 `npx vue-tsc -b && npx vite build`。
   > Docker 构建前端时会执行 `vue-tsc`，**任何 TypeScript 类型错误（包括未使用的变量 / 导入）都会让整个 CI 失败**，后端镜像可能已推送成功，但前端失败时整个 workflow 显示红色。
2. `git push origin main`，到 GitHub → Actions → `Build & Push Docker Images` 等待变绿（约 3 分钟）。

### 4.2 服务器

```bash
ssh ubuntu@152.136.11.140
cd ~/musespace/code

# 1) 同步代码（compose 等配置有变更时需要；务必走代理，见第 5 节）
git -c http.proxy=http://127.0.0.1:7890 pull --ff-only origin main

# 2) 经代理拉取最新镜像并导入本地 Docker（比 docker compose pull 快约 100 倍）
export HTTPS_PROXY=http://127.0.0.1:7890
for n in api web; do
  skopeo copy --authfile ~/.docker/config.json \
    docker://ghcr.io/explodewith-star/musespace-$n:latest \
    docker-daemon:ghcr.io/explodewith-star/musespace-$n:latest
done

# 3) 用本地镜像重建容器（--pull never 防止 compose 又去直连 ghcr）
cd ~/musespace/code/muse-space/deployment
docker compose up -d --no-build --pull never --no-deps api web
```

只改了后端就只更新 `api`，只改了前端就只更新 `web`。

### 4.3 验证

```bash
cd ~/musespace/code/muse-space/deployment
docker compose ps                                   # 两个容器都是 Up
docker logs musespace-api --since 3m 2>&1 | grep -E 'ERR|Migration'
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1/               # 期望 200
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1/api/projects    # 期望 200
```

- 启动时会自动执行数据迁移，成功会看到 `[Migration] <版本号> applied`；失败会看到 `[WRN] ... Skipped ...`，需要排查。
- `/api/health` **不存在**，返回 404 是正常的，不要拿它判断健康。

---

## 5. 代理加速（重点）

### 为什么需要

服务器在国内，直连 GitHub / ghcr.io 非常慢（实测约 60KB/s，拉一个后端镜像要几十分钟甚至超时）。我们在另一台**首尔服务器**上搭了代理，并在这台服务器上跑了 Clash Meta（mihomo）客户端，**需要时显式走代理**。

### 现状

| 项目 | 内容 |
|---|---|
| 程序 | mihomo v1.19.34（`linux-amd64-compatible`），位于 `~/mihomo/mihomo` |
| 配置 | `~/mihomo/config.yaml`（权限 600），由首尔服务器提供的 Clash Meta 订阅生成；订阅链接在本机 `.env.cloud` 的 `CLASH_SUB_URL` |
| 监听 | **仅 `127.0.0.1:7890`**（HTTP + SOCKS 混合端口，`allow-lan: false`，外部访问不到） |
| 节点 | 订阅里有 4 个首尔节点（Shadowsocks ×3、Hysteria2 ×1），策略组 `Proxy`，规则 `MATCH,Proxy`（走代理的流量全部出首尔） |
| 实测 | 经代理下载约 6.7MB/s，30 秒拉完整个后端镜像 |

### 关键约定

- **只有显式指定代理的命令才会走代理**，系统和 Docker 守护进程**没有**全局代理，不会影响其他容器。
- **不要给 Docker 守护进程配置代理**（那需要重启 Docker，会中断同机的 Jenkins / Nexus 数据库）。所以拉镜像用 `skopeo` 而不是 `docker pull`。
- 对 `git` 用 `-c http.proxy=...`，对 `skopeo` / `curl` 用环境变量 `HTTPS_PROXY`。

### 常用命令

```bash
# 检查代理是否在运行
ss -ltnp | grep 7890
curl -s -x http://127.0.0.1:7890 -o /dev/null -w '%{http_code}\n' https://ghcr.io/v2/   # 401 表示通了（未认证）

# 拉代码
git -c http.proxy=http://127.0.0.1:7890 pull --ff-only origin main

# 拉镜像
HTTPS_PROXY=http://127.0.0.1:7890 skopeo copy --authfile ~/.docker/config.json \
  docker://ghcr.io/explodewith-star/musespace-api:latest \
  docker-daemon:ghcr.io/explodewith-star/musespace-api:latest
```

### 代理没起来 / 服务器重启后

mihomo 目前是用 `nohup` 手动启动的，**不会开机自启**，服务器重启后需要重新启动：

```bash
cd ~/mihomo
pkill -x mihomo
nohup ./mihomo -d ~/mihomo > mihomo.log 2>&1 &
sleep 3; ss -ltnp | grep 7890; tail -n 5 mihomo.log
```

### 刷新订阅（节点变更时）

订阅地址**只有从服务器上才能访问**（本机直连会被重置），所以在服务器上更新：

```bash
cd ~/mihomo
curl -sk -A clash.meta -o config.yaml.new '<CLASH_SUB_URL 的值>'
# 确认文件里 mixed-port 是 7890 且 allow-lan 是 false，再替换并重启
mv config.yaml.new config.yaml && chmod 600 config.yaml
pkill -x mihomo; nohup ./mihomo -d ~/mihomo > mihomo.log 2>&1 &
```

### 重新安装 mihomo / skopeo（服务器重装时）

- **mihomo**：服务器直连 GitHub 下不动，在**本机**下载 `mihomo-linux-amd64-compatible-vX.Y.Z.gz`，用 SFTP/scp 传到服务器 `/tmp`，然后 `gunzip -c /tmp/mihomo-*.gz > ~/mihomo/mihomo && chmod +x ~/mihomo/mihomo`，再放入 `config.yaml` 启动。
- **skopeo**：`sudo apt-get install -y skopeo`（走国内 apt 源即可）。

---

## 6. 数据库

- PostgreSQL 在**同一台服务器**上，容器名 `musespace_db`（`pgvector/pgvector:pg16`），数据库 `musespace_dev`，Hangfire 使用其中的 `hangfire` Schema。
- 连接串在服务器 `deployment/.env` 的 `DB_CONNECTION_STRING`。
- ⚠️ **本机开发环境连接的也是这个库**（本机后端日志里 `Host: 152.136.11.140, DB: musespace_dev`）。也就是说：
  - 本机跑迁移 / 启动后台任务会直接改线上数据；
  - 启动时自动执行的一次性迁移（`schema_migrations` 表记录版本）无论在本机还是服务器先执行，另一边都会跳过；
  - 本机后端和服务器后端会**同时消费同一份 Hangfire 队列**。
- 数据库初始化步骤见 [pg/创建pg数据库.md](../pg/创建pg数据库.md)。

---

## 7. 排查速查表

| 现象 | 原因 | 处理 |
|---|---|---|
| `docker compose pull` 报 `denied` | 服务器 ghcr 登录 Token 过期 / 无权限 | 按 [第 2 节](#github-token-清单) 续期并 `docker login` |
| 拉镜像 / `git pull` 极慢或卡住 | 直连境外网络慢 | 走代理，见 [第 5 节](#5-代理加速重点) |
| 代理命令报 `connection refused` | mihomo 没在运行（服务器重启过） | 按 [第 5 节](#代理没起来--服务器重启后) 重启 |
| GitHub Actions 红色，日志里是 `npm run build` / `TS2xxx` | 前端 TypeScript 类型错误 | 本地先跑 `npx vue-tsc -b` 修复再推送 |
| 容器重建后原著文件"消失" | 项目名变了，挂到了新数据卷 | 确认 `.env` 有 `COMPOSE_PROJECT_NAME=muse-space`；旧卷 `muse-space_musespace-data` 仍在 |
| 启动日志出现 `Skipped ... migration` | 迁移 SQL 出错（如 PostgreSQL 列名大小写，EF 生成的列名是 `"Category"` 这类带引号的大驼峰） | 查看 WRN 里的 SQL 错误，修 SQL 后重新部署 |
| `docker logs` 正常但接口 500 | 配置缺失（如 `Auth__JwtSecret` 为空时后端直接拒绝启动） | `docker compose logs api --tail=100` |
| 清理 `logs/` 报权限不足 | 日志目录属主是 root | 加 `sudo` |
| `docker compose up` 又开始慢速下载镜像 | 漏了 `--pull never` / `--no-build` | 先用 skopeo 导入镜像，再带这两个参数启动 |

---

## 8. 待改进（尚未做）

- 给 mihomo 配置 systemd 服务，实现开机自启。
- 配置 SSH 密钥免密登录，并关闭密码登录。
- 把 GitHub Actions 改成构建完成后自动部署（目前需手动登录服务器）。
- `deployment/.env` 里 `DOCKERHUB_USERNAME` 是早期遗留项，可清理。
- ASP.NET Data Protection 密钥目录没有持久化（容器重建后会丢），目前无影响，若以后依赖它加密 Cookie 需挂载卷。
