# MuseSpace LLM Gateway

个人开发用的独立 OpenAI 兼容模型转发服务：上游模型凭据与模型名只放服务器，调用方使用我们自己签发的 `msk_` key。开发机通过 `https://<服务器>:8788/v1` 加 key 直接调用，服务器本机可用 `127.0.0.1:8787`。

- 部署与验证记录：[模型转发服务](../../docs/12-部署与运维/模型转发服务.md)
- 使用说明（本地配置、key 签发、切换模型、排障）：[模型转发服务使用指南](../../docs/12-部署与运维/模型转发服务使用指南.md)

## 目录内容

| 文件 | 说明 |
| --- | --- |
| `gateway.py` | 服务程序（Python 3 标准库，无第三方依赖） |
| `issue_key.py` | 签发 `msk_` key，只把 SHA-256 写入 `keys.txt` |
| `musespace-llm-gateway.service` | systemd 单元（用户 `musespace-gateway`，`/opt/musespace-llm-gateway/`） |
| `certbot-deploy-hook.sh` | 证书续期后复制给网关，由 `install.sh` 安装 |
| `install.sh` | 安装/更新脚本，须用 `sudo` 运行 |
| `gateway.env.example` | 服务器私有配置模板 |

`gateway.env`（含上游 key）和 `keys.txt`（key 哈希）不入库，只在服务器 `/opt/musespace-llm-gateway/` 维护。

## 安装或更新

在目标 Linux 主机（systemd + python3）的仓库目录执行：

```bash
sudo bash muse-space/deployment/llm-gateway/install.sh
```

首次安装若缺少 `gateway.env` / `keys.txt`，脚本会提示把 `gateway.env.example` 复制为 `gateway.env` 填入凭据，并用 `sudo python3 /opt/musespace-llm-gateway/issue_key.py <name>` 生成第一把 key，然后重跑脚本。
