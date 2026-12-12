# MuseSpace 服务器对接手册

> 2026-12-12 更新。生产版本以运行容器的版本标签和镜像 ID 为准。参见 [版本核对与发布验收](./release-checks.md)。
>
> 本文只写结构、命令和约定，**不含任何密码 / Token**。凭据存放位置见 [第 2 节](#2-凭据存放位置)。

---

## 1. 一眼看懂

| 项目 | 内容 |
|---|---|
| 服务器 | 腾讯云**轻量应用服务器**（Lighthouse，北京，实例名 `Docker CE-8q1o`，4C4G/40G，**2027-04-20 到期**），`152.136.11.140`，Ubuntu 24.04，x86_64，主机名 `VM-0-14-ubuntu` |
| 登录 | `ssh ubuntu@152.136.11.140`（**密码登录**，未配置免密密钥） |
| 访问地址 | **`https://152.136.11.140`**（前端 Nginx 容器，`/api`、`/hubs` 反代到后端）。`http://` 会自动 301 跳转到 https；证书是 Let's Encrypt **IP 证书**（浏览器可信，6 天有效期，自动续期，见 [第 6 节](#6-https-证书)） |
| 代码仓库 | `https://github.com/Explodewith-star/MuseSpace`（服务器用 **HTTPS** 克隆，公开仓库，拉代码无需凭据） |
| 镜像仓库 | `ghcr.io/explodewith-star/musespace-api`、`musespace-web`（**私有**，服务器必须登录才能拉） |
| 构建方式 | 分支验证只运行测试和编译。main 推送触发构建及镜像发布，生产容器仍由运维人员切换 |
| 国内网络 | 直连已验证可读取 GitHub Actions 和 GHCR 镜像配置。传输速度以当次测试为准，[代理](#5-代理加速重点)可按需使用。 |

原著上传支持单文件 50 MiB。Nginx 和 API 为 multipart 请求预留 52 MiB。更新上传功能后从公网 HTTPS 入口验证。

```
main 收到推送 ──► GitHub Actions 构建镜像 ──► ghcr.io (私有)
                                                  │
        服务器（按提交拉取）◄──────────────────────┘
        ~/musespace/code/muse-space/deployment
        ├─ musespace-api  (:8080，仅容器网络内部)
        └─ musespace-web  (:80 跳转 / :443 对外)
                 │
                 └──► PostgreSQL musespace_dev（见第 7 节）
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
│   │       ├── logs/              # 后端日志（root 属主，清理需 sudo）
│   │       ├── certs/             # HTTPS 证书与私钥（certbot 自动写入，不入库）
│   │       ├── acme-webroot/      # Let's Encrypt 验证文件目录（不入库）
│   │       └── https/             # 证书申请 / 续期脚本（见第 6 节）
│   └── muse-space-web/
├── backup-<时间戳>/               # 2026-12-08 迁移前的旧部署目录备份，确认无误后可删
~/mihomo/                          # 代理程序与配置（见第 5 节）
/opt/certbot/                      # certbot（独立 venv）；证书原件在 /etc/letsencrypt/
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

### 4.1 确定目标提交

开发分支先运行 `bash scripts/verify.sh`。合并后确认 main 对应的 `Build & Push Docker Images` 运行成功，复制它的**完整提交号**。两份镜像必须属于同一次成功发布。参照[发布验收](./release-checks.md)检查任务、资源、迁移及回退准备。

### 4.2 手动切换

在已获授权的维护窗口执行。先检查工作区及配置差异。下面的 Bash 函数只接受指定 main 提交，保留当前容器的镜像 ID，并在两份候选镜像校验成功后才重建服务。记录它打印的回退信息。单机切换可能短暂中断服务。

```bash
publish_musespace() (
  set -euo pipefail
  local sha="$1" service image ref old
  [[ "$sha" =~ ^[0-9a-f]{40}$ ]]
  cd ~/musespace/code
  test "$(git branch --show-current)" = main
  test -z "$(git status --porcelain --untracked-files=no)"
  git fetch origin main
  test "$(git rev-parse FETCH_HEAD)" = "$sha"
  git merge --ff-only "$sha"
  test "$(git rev-parse HEAD)" = "$sha"
  cd muse-space/deployment
  for service in api web; do
    old=$(docker inspect -f '{{.Image}}' "musespace-$service")
    printf '%s previous=%s\n' "$service" "$old"
    docker image tag "$old" "musespace-rollback-$service:$sha"
    image="ghcr.io/explodewith-star/musespace-$service"
    ref="$image:$sha"
    skopeo copy --authfile "$HOME/.docker/config.json" "docker://$ref" "docker-daemon:$ref"
    test "$(docker image inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$ref")" = "$sha"
    docker image inspect -f '{{.Id}}' "$ref"
  done
  test "$(git ls-remote origin refs/heads/main | cut -f1)" = "$sha"
  for service in api web; do
    image="ghcr.io/explodewith-star/musespace-$service"
    docker image tag "$image:$sha" "$image:latest"
  done
  docker compose up -d --no-build --pull never --no-deps api web
)
```

传入确认过的提交号执行 `publish_musespace "$SHA"`。上述步骤保留了现有 Compose 的本地 latest 引用，禁止在切换时再从网络拉取 latest。首次部署没有旧容器，请走[首次初始化](./deployment.md)流程。

### 4.3 验证

```bash
cd ~/musespace/code
docker inspect -f '{{.Name}} {{.State.Status}} {{.Image}} {{index .Config.Labels "org.opencontainers.image.revision"}}' musespace-api musespace-web
# 以下命令需在 scripts/release_status.py 已合入后执行
python3 -I -B scripts/release_status.py --registry
curl -fsS --max-time 12 -o /dev/null -w '%{http_code}\n' https://152.136.11.140/projects
curl -fsS --max-time 12 https://152.136.11.140/api/projects | python3 -c 'import json,sys; json.load(sys.stdin)'
```

逐项确认状态、镜像 ID 和版本标签。浏览器打开项目并复测本次修复。若启动失败且数据兼容，恢复上版配置，将两个 `musespace-rollback-<服务名>:<本次目标 SHA>` 分别标记为对应的本地 latest，使用相同的 `--no-build --pull never --no-deps` 参数重建两项服务，按回退版本重新验收。

- 启动时会自动执行数据迁移，成功会看到 `[Migration] <版本号> applied`；失败会看到 `[WRN] ... Skipped ...`，需要排查。
- `/api/health` **不存在**，返回 404 是正常的，不要拿它判断健康。
- 更新 `web` 镜像时，**浏览器里已打开的旧页面**（还是 `http://`）的 SignalR 请求会被 301，刷新页面即可。

---

## 5. 代理加速（重点）

### 使用条件

2026-12-12 核对时，直连 GitHub 和 GHCR 元数据成功，原代理路径不可用。读取镜像配置不代表完整镜像的下载速度。优先验证直连，仅在确认代理可用后按命令启用。不要更改 Docker 守护进程的全局设置。

### 历史配置

| 项目 | 内容 |
|---|---|
| 程序 | mihomo v1.19.34（`linux-amd64-compatible`），位于 `~/mihomo/mihomo` |
| 配置 | `~/mihomo/config.yaml`（权限 600），由首尔服务器提供的 Clash Meta 订阅生成；订阅链接在本机 `.env.cloud` 的 `CLASH_SUB_URL` |
| 监听 | **仅 `127.0.0.1:7890`**（HTTP + SOCKS 混合端口，`allow-lan: false`，外部访问不到） |
| 节点 | 订阅里有 4 个首尔节点（Shadowsocks ×3、Hysteria2 ×1），策略组 `Proxy`，规则 `MATCH,Proxy`（走代理的流量全部出首尔） |
| 历史实测 | 经代理下载约 6.7MB/s，30 秒拉完整个后端镜像 |

### 关键约定

- **只有显式指定代理的命令才会走代理**，系统和 Docker 守护进程**没有**全局代理，不会影响其他容器。
- **不要给 Docker 守护进程配置代理**（那需要重启 Docker，会中断同机的 Jenkins / Nexus 数据库）。所以拉镜像用 `skopeo` 而不是 `docker pull`。
- 对 `git` 用 `-c http.proxy=...`，对 `skopeo` / `curl` 用环境变量 `HTTPS_PROXY`。

### 常用命令

```bash
# 检查代理是否在运行
ss -ltnp | grep 7890
curl -s -x http://127.0.0.1:7890 -o /dev/null -w '%{http_code}\n' https://ghcr.io/v2/   # 401 表示通了（未认证）

# 需要时仅为当前子进程启用已验证的代理
HTTPS_PROXY=http://127.0.0.1:7890 git ls-remote origin refs/heads/main
```

### 恢复代理（仅在确需使用时）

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

## 6. HTTPS 证书

### 现状

| 项目 | 内容 |
|---|---|
| 入口 | 前端容器 `musespace-web` 的 Nginx 监听 80 和 443：443 提供站点，80 只用于证书验证并把其余请求 301 到 HTTPS |
| 证书 | **Let's Encrypt IP 证书**（没有域名，直接给 IP `152.136.11.140` 签发），浏览器可信，无警告 |
| 有效期 | **约 6 天**（IP 证书只能是 6 天的 `shortlived` 配置），所以**必须依赖自动续期** |
| 签发工具 | certbot ≥ 5.4，装在独立 venv `/opt/certbot`（Ubuntu 自带的版本太老，不支持 IP 证书） |
| 验证方式 | HTTP-01：Let's Encrypt 从公网访问本机 80 端口的 `/.well-known/acme-challenge/`，文件放在 `deployment/acme-webroot/`（挂载进 Nginx 容器） |
| 证书位置 | 原件 `/etc/letsencrypt/live/musespace-ip/`；Nginx 实际读取的是复制到 `deployment/certs/{fullchain,privkey}.pem` 的副本 |
| 自动续期 | systemd timer `musespace-certbot-renew.timer`，每天 03:00、15:00（随机延迟 ≤30 分钟）执行 `certbot renew`；续期成功后由 `https/certbot-deploy-hook.sh` 复制证书并 `nginx -s reload` |
| 防火墙 | 腾讯云轻量防火墙已放行 TCP 80 / 443（全部 IPv4），无需再改 |
| 临时证书 | 容器启动时如果 `certs/` 里没有证书，会自动生成一张自签名临时证书，保证 Nginx 能启动（浏览器会警告），之后由 certbot 的真实证书覆盖 |

相关文件：`muse-space-web/nginx.conf`、`muse-space-web/docker/40-selfsigned-cert.sh`、`muse-space/deployment/docker-compose.yml`、`muse-space/deployment/https/`。

### 日常检查

```bash
# 证书到期时间（服务器上）
sudo /opt/certbot/bin/certbot certificates
# 定时器是否在跑、下次触发时间
systemctl list-timers musespace-certbot-renew.timer --no-pager
# 最近一次续期日志
sudo tail -n 30 /var/log/letsencrypt/letsencrypt.log
# 模拟续期（不会真的签发）
sudo /opt/certbot/bin/certbot renew --dry-run
# 从外部检查证书到期时间
echo | openssl s_client -connect 152.136.11.140:443 2>/dev/null | openssl x509 -noout -dates
```

### 手动续期 / 重新签发

```bash
# 强制续期一次（比如定时器出问题时）
sudo HTTPS_PROXY=http://127.0.0.1:7890 /opt/certbot/bin/certbot renew --force-renewal
```

- 续期时 certbot 访问 Let's Encrypt API 走本机代理（定时器的 service 里已带上 `HTTPS_PROXY`），验证请求则是 Let's Encrypt 直接访问本机 80 端口，**不经过代理**。
- 首次部署 / 服务器重装：确认 80 端口通且 `musespace-web` 已用带 443 的新镜像运行后，执行
  `cd ~/musespace/code/muse-space/deployment/https && sudo PUBLIC_IP=152.136.11.140 PROXY=http://127.0.0.1:7890 sh setup-https.sh`，脚本会安装 certbot、签发证书并启用续期定时器。
- 服务器上的 pip 默认指向腾讯云内网镜像，经代理访问不通；`setup-https.sh` 在指定了 `PROXY` 时会改用 `pypi.org`。

### 注意事项

- **IP 变了证书就失效**。证书是绑定 IP 的，换服务器 / 换公网 IP 后要重新执行 `setup-https.sh`（建议到时候一并考虑申请域名）。
- **不要开启 HSTS**：证书只有 6 天，一旦续期出问题，HSTS 会让浏览器无法"点继续访问"，用户被彻底锁在外面。
- 80 端口不能被占用或关掉，否则续期会失败。
- 所有请求现在走 HTTPS 后，任何还在使用 `http://152.136.11.140/...` 的客户端（脚本、书签）会收到 301；POST 请求被 301 后会变成 GET，需要改成 `https://`。

---

## 7. 数据库

- PostgreSQL 在**同一台服务器**上，容器名 `musespace_db`（`pgvector/pgvector:pg16`），数据库 `musespace_dev`，Hangfire 使用其中的 `hangfire` Schema。
- 连接串在服务器 `deployment/.env` 的 `DB_CONNECTION_STRING`。
- 历史配置曾将开发机连接到生产库。即便库名含 `dev`，也不能据此判断环境。运行 API 前核对实际主机和库名，避免消费生产 Hangfire 队列或触发线上迁移。Codex 环境使用[独立开发数据库](./codex-cloud.md)。
- 数据库初始化步骤见 [pg/创建pg数据库.md](../pg/创建pg数据库.md)。

---

## 8. 排查速查表

| 现象 | 原因 | 处理 |
|---|---|---|
| 浏览器提示证书过期 / 不安全 | 6 天证书续期失败 | 看 `sudo tail -n 50 /var/log/letsencrypt/letsencrypt.log`，确认 80 端口通、代理在运行，然后手动续期（见第 6 节） |
| `https://` 打不开但 `http://` 正常 | `musespace-web` 没映射 443，或腾讯云防火墙没放行 443 | `docker compose ps` 看端口是否有 `443->443`；防火墙在轻量应用服务器实例的"防火墙"页 |
| `musespace-web` 起不来，日志提示证书文件错误 | `certs/` 里的文件损坏 / 为空 | 删除 `deployment/certs/*.pem` 后重启容器，会自动生成临时证书，再执行 `certbot renew --force-renewal` |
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

## 9. 待改进（尚未做）

- 给 mihomo 配置 systemd 服务，实现开机自启。
- 配置 SSH 密钥免密登录，并关闭密码登录。
- **安全风险**：腾讯云防火墙目前对**全部 IPv4** 放行了 `6286`（`musespace-PG`，PostgreSQL）以及 `3389`（Windows 远程桌面，本机是 Linux 用不到）。数据库暴露在公网，建议把 6286 的来源限制为公司网络 `69.41.68.0/24` 和本机出口 IP，并关闭 3389。注意：容器内的后端连接数据库用的是公网 IP，收紧前要确认服务器自己的访问不受影响（可改用 Docker 内网地址）。
- 申请域名后改用普通域名证书（90 天，续期更稳，也不再绑定 IP）。
- 只读核对和生产切换分开管理。启用自动切换前，先验证资源余量、拉取速度、失败暂停和数据兼容回退。
- `deployment/.env` 里 `DOCKERHUB_USERNAME` 是早期遗留项，可清理。
- ASP.NET Data Protection 密钥目录没有持久化（容器重建后会丢），目前无影响，若以后依赖它加密 Cookie 需挂载卷。
