# 本地工具

Git、Python 3.10+ 标准库，额度读取另需已登录的 Codex CLI。在可信仓库根运行。所有命令均以 `python -B muse-space/docs/13-AI协作/08-自动化/progress.py` 起头。

| 参数 | 效果 |
| --- | --- |
| `status --remote` | 实查 origin 当前同名分支，列出 HEAD、工作区、交接后至多 15 条提交、最新快照、心跳、额度、最近验证。省略参数只看缓存 |
| `start` / `stop` | 后台运行或请求停止。每工作副本一把进程锁。停止后等 `monitor.running` 为 false 再重启。重启电脑、换副本或更新脚本后复查 |
| `quota` / `save` | 立即刷新双窗口，或强制拍摄一次快照。参见[额度管理](../07-会话交接/额度管理规范.md) |
| `list` / `export snapshot-数字.zip` | 列表从老到新。用列表中的真实文件名导出。校验路径和 SHA-256 后写到新临时目录，原工作区不动 |
| `verified pass ci --run 运行号` | 在人工核实目标提交和结论后写本地最近一次验证，结果可选 `pass/fail/partial`，范围可选 `local/ci/product`。不会代查 CI |

`monitor.fresh` 表示心跳在周期加 60 秒内。检查 `errors`、`allowance_stale`、`partial`、`local.skipped`、`needs_review` 和 `verification_matches`。后两项只能辅助排查，验证范围及结果仍需查证。工具不修改 Git 暂存区、分支或远端。不注册开机任务，不保证跨重启运行。

## 数据边界

数据在 `git rev-parse --absolute-git-dir` 对应目录的 `ms-progress` 中。新快照完成后原子替换指针，未变化自动去重，保留最近 30 份。文件内容单份最多 512 KiB，每个快照内容合计 6 MiB，另有清单和压缩开销。目录仅限本机受信任用户保管，ZIP 未加密。导出目录由使用者在核对后清理。

仅复制指定源码目录、测试、脚本、工作流、协作目录等允许的文本，具体见 [progress.py](progress.py)。忽略的未跟踪文件不收集。疑似凭据、二进制、超限、冲突、受排除路径等可能只记录文件名和状态。过滤可能误判和漏判，严禁在仓库放入私有正文、日志、密钥或导出的原始提示。不要上传快照。检查跳过项并单独保护必要材料。

`python -B muse-space/docs/13-AI协作/08-自动化/check.py --staged` 检查将要提交的内容。`--base 提交号` 对比 HEAD，`--ci` 读取 Actions 事件。[维护规范](../../05-研发工作规范/文档维护规范.md)说明检查边界。

迁移后脚本位于 `muse-space/docs/13-AI协作/08-自动化/`。新快照覆盖活动文档，旧路径快照按原名导出到独立临时目录。核对[迁移索引](../../16-历史归档/旧版文档迁移索引.md)后手工合并，切勿直接覆盖。

---

[文档中心](../../README.md) · [上一级](../README.md)

- [check.py](check.py)
- [progress.py](progress.py)
- [quota.py](quota.py)
- [test_collaboration.py](test_collaboration.py)
- [文档映射.json](文档映射.json)
