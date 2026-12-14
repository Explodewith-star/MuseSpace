# Git分支与提交规范

Codex 的长期工作分支为 `codex-staging`。新工作副本用 `git clone --branch codex-staging https://github.com/Explodewith-star/MuseSpace.git` 检出。已有副本先用 `git status -sb` 检查并保护本地改动，再运行 `git fetch origin`、`git switch codex-staging` 和 `git pull --ff-only origin codex-staging`。多人同时推进时，先整合远端新增提交，再推送到同一分支。

在工作分支核对远端、HEAD 和未提交改动。只暂存本次范围，按[文档维护规范](文档维护规范.md)同步检查点与交接，推送后用 `git ls-remote origin refs/heads/codex-staging` 对齐远端完整 SHA，再查该 SHA 的 GitHub CI。接手时若代码已经在远端，不再重复提交或推送；若候选只在授权工作区或交接包，先核原始 SHA、父提交及 SHA-256，再将原提交快进到 `codex-staging`。远端有新提交、权限未确认或哈希不符即停止并向 PM 核对；不要强推，也不要改 `main`。只有文档位于候选代码之上时，备注原始代码 SHA 及文档提交，验收以最终候选 SHA 的 CI 和 PM 复验分别记载。

[返回研发工作规范](README.md)
