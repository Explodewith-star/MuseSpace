# 版本核对与发布验收

## 当前流程

| 阶段 | 触发条件 | 可确认的结果 |
| --- | --- | --- |
| [Validate MuseSpace](../../../.github/workflows/validate.yml) | 推送到 `codex/**` 或向 main 发起 PR | 使用只读仓库权限执行 [verify.sh](../../../scripts/verify.sh)，不上传镜像 |
| [Build & Push Docker Images](../../../.github/workflows/docker-publish.yml) | main 收到推送或手动触发工作流 | 测试后推送 API 和 Web 镜像。每个镜像都有提交号标签和 OCI 版本标签 |
| 生产发布 | 运维人员确认并切换 | 通过运行容器版本、HTTPS 检查和浏览器回归确认 |

两次镜像推送先后发生。若 Web 构建失败，API 的 latest 可能已更新。发布只选取同一完整提交号对应的两份镜像，核对匹配的 main 推送工作流成功后再操作。不要只看服务器 Git HEAD 或浮动标签。

## 只读核对

在已经配置 Docker 权限的生产机上，使用已审核的 [release_status.py](../../../scripts/release_status.py)。脚本仅需 Python 3 标准库和 Docker CLI。附加镜像核对还需要 skopeo 和本机 GHCR 只读凭据。脚本不拉镜像层、不写入仓库、不启动服务，也不执行部署。

```bash
python3 -I -B scripts/release_status.py
python3 -I -B scripts/release_status.py --registry
```

在仓库根目录运行。若脚本尚未合入生产机的代码，使用审核通过的脚本副本。普通检查最多发送三次 GitHub API 请求，先取 main，再按 SHA 查询指定工作流的 push 记录，最后确认 main 没有前移。手动触发的构建不作为自动发布依据。

| 状态 | 退出码 | 处理 |
| --- | --- | --- |
| `current` | 0 | 两个运行容器均与 main 匹配，继续验证业务 |
| `different_revision` | 1 | 两容器一致但与 main 不同，比较差异再决定是否发布 |
| `mixed_revisions` 或 `registry_mismatch` | 1 | 停止发布，排查前后端或镜像标签不一致 |
| `no_matching_success` 或 `main_changed` | 1 | 等待目标提交构建完成后重查 |
| `unknown` | 2 | 检查网络、API 限流、权限、容器状态及版本标签 |

注册表核对检查的是配置标签。实际发布时还需记录下载的镜像 ID 或内容摘要。版本不同不能直接作为切换指令。

## 发布与回退

1. 确认没有正在执行的生成和导入任务，检查可用内存、磁盘、备份和部署变更。涉及数据库或启动时自动迁移时，先确认旧版兼容性和恢复路径。记录两份旧镜像 ID，保留原有配置。
2. 按[服务器手册](./server-handbook.md) 同步配置、拉取目标版本、检查两份镜像标签。再次确认 main 后，只重建 API 和 Web。单机重建可能暂时出现 502 或断开 SignalR。
3. 检查容器运行状态和提交号，确认 HTTPS 项目页、主脚本及项目 API 返回预期内容。用浏览器回归本次改动，记录 Actions 链接、提交号、两份镜像 ID 和测试结果。
4. 切换前失败就保留旧容器。切换后失败且数据兼容时，选择记录的两份旧镜像和配置成对回退，并再次验证。此时可能正常返回 `different_revision`，需要对照回退目标。若迁移不兼容，先暂停发布并按备份恢复方案处理。镜像回退不会撤销数据库写入。

## 自动化范围

只读检查可作为独立的短时任务定期执行。部署脚本应与项目工作区分离并做版本校验，禁止直接定时执行随 main 更新的任意脚本。自动下载、切换、失败暂停和回退均需单独启用及验收。当前分支的工作流和检查程序不会切换生产容器。
