# 自动化测试

保存测试命令、提交、用例数和失败断言。

---

[文档中心](../../README.md) · [上一级](../README.md)

## P1-M4-OFF-01 · 首稿离线统计

[单章门槛](../../04-重构计划/P1-生成质量与首案验收/04-详细实施方案.md)是 4 类各 3 份首次结果，至少 10 份可接写、11 份符合基础要求，至多 1 份整章重写，关键约束和严重逻辑误放分别为零。这里只用虚构编号、摘要和评分验证统计，不读取正文，不运行生成链路，不作文学判断。

在仓库根目录使用 Python 3 标准库。以下为隔离临时目录演示，两个输入文件均由[回归用例](../../../../scripts/test_p1m4_offline.py)的人工边界值构造，不是实际盲评。

```sh
python3 -B -m unittest discover -s scripts -p 'test_p1m4_offline.py' -v
tmp=$(mktemp -d)
PYTHONPATH=scripts python3 -B - "$tmp" <<'PY'
import json, pathlib, sys
from test_p1m4_offline import boundary
batch, reviews = boundary()
for name, data in (("batch", batch), ("reviews", reviews)):
    (pathlib.Path(sys.argv[1]) / (name + ".json")).write_text(json.dumps(data), encoding="utf-8")
PY
python3 -B scripts/p1m4_offline.py blind "$tmp/batch.json"
python3 -B scripts/p1m4_offline.py score "$tmp/batch.json" "$tmp/reviews.json"
```

- **保管方**：私有清单含完整 40 位 `candidate_sha`、每批独立保密的 `blind_seed`、`drafts` 数组。摘要与种子为 64 位小写十六进制。每条记录为 `slot`（A1 至 D3，字母代指类别）、`attempt`、`kind`、`content_sha256`。每个位置必须有一次 `1/first`，未交付填 null，计入 12 份分母且两项正向指标均失败。后续尝试编号大于 1，类型为 `retry` 或 `revision`，单列在 `excluded_later`，不补缺、不改分。重复首稿摘要、重复尝试或缺位均拒绝。
- **盲评方**：只接收 `blind` 输出的已交付摘要索引，按盲号排序。每条只含 `blind_id`、`content_sha256` 和绑定该候选的 `binding`。不发送清单、类别、答案、生成方式、旧评或统计报告。评分数组逐项原样携带这三项；`state=reviewed` 另需 `evidence_sha256` 和五个布尔值 `continuable`、`baseline`、`full_rewrite`、`key_false_clear`、`severe_false_clear`。缺评、`pending`、`unreviewed`、`insufficient_evidence`、过期或证据字段不全均不计成功，也不能据此断言零误放。
- **复核方**：`score` 输出逐项凭据、评分或未决原因、总计与失败规则。退出码 0 表示离线统计达线，1 表示未达线或仍有未决，2 表示输入无效（如重复评审），不输出部分结论。工具不保存历史，冻结清单和原始评审需另行只读保管；摘要关联不等于身份签名、证据真实性或语义正确性。不能以此宣布正式 M4 通过或启动后续阶段。

## 2026-12-25 · V5 工程证据边界

保全的最终隔离候选既有开发断言：45/45 基础条件、37/37 最终来源与前章绑定/迁移负控。后续独立实际首章通过生成、盲审、采用及冷恢复；第二章真实请求回传超时，未产生可采用的产品稿件。持久化交付实验的 34 项局部组件通过不计作独立端到端通过。云端执行中断原因未明，不补写测试结果。公开测试夹具不使用私有稿件或账号。本次公开同步前，暂存文档结构检查通过，协作规范测试 18/18，匿名化的前端身份测试 9/9；当前环境未找到 dotnet 命令，未重新运行全量后端构建或真实产品验证。当前提交的 CI 另行核实。
