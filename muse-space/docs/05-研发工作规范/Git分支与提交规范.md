# Git分支与提交规范

Codex 的长期工作分支为 `codex-staging`。新工作副本用 `git clone --branch codex-staging https://github.com/Explodewith-star/MuseSpace.git` 检出。已有副本先用 `git status -sb` 检查并保护本地改动，再运行 `git fetch origin`、`git switch codex-staging` 和 `git pull --ff-only origin codex-staging`。多人同时推进时，先整合远端新增提交，再推送到同一分支。

在工作分支核对远端、HEAD 和未提交改动。只暂存本次范围，按[文档维护规范](文档维护规范.md)同步检查点与交接，推送后核对同一提交的 CI。

[返回研发工作规范](README.md)
