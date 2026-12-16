# Git分支与提交规范

Codex 的长期工作分支为 `codex-staging`。新工作副本用 `git clone --branch codex-staging https://github.com/Explodewith-star/MuseSpace.git` 检出。已有副本先用 `git status -sb` 检查并保护本地改动，再运行 `git fetch origin`、`git switch codex-staging` 和 `git pull --ff-only origin codex-staging`。Dot 轮换时，交出方记录最后一次推送与未推改动，停止重复操作。接手方核实远端新增提交及在途 CI，确认由谁继续推送。遇到分叉，保留双方历史并按下文核对。

在工作分支核对远端、HEAD 和未提交改动。只暂存本次范围，按[文档维护规范](文档维护规范.md)同步检查点与交接，推送后用 `git ls-remote origin refs/heads/codex-staging` 对齐远端完整 SHA，再查该 SHA 的 GitHub CI。按[实际工作流](../../../.github/workflows/validate.yml)逐项核对运行号、重跑轮次和结论。当前包括 `verify`、`gateway`、`gateway-restore`。缺失、跳过、失败或旧版本的结果均不能当作本次通过。检查项改变时执行[流程变动确认](文档维护规范.md)。接手时若代码已经在远端，不再重复提交或推送；若候选只在授权工作区或交接包，先核原始 SHA、父提交及 SHA-256，再将原提交快进到 `codex-staging`。远端有新提交、权限未确认或哈希不符即停止并向 PM 核对；不要强推，也不要改 `main`。只有文档位于候选代码之上时，备注原始代码 SHA 及文档提交，验收以最终候选 SHA 的 CI 和 PM 复验分别记载。

[返回研发工作规范](README.md)
