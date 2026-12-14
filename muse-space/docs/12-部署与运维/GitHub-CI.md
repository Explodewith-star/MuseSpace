# GitHub-CI

[验证工作流](../../../.github/workflows/validate.yml)在仓库根目录执行协作检查和恢复测试，再核对构建及隔离验证。推送到 `codex-staging` 或 `codex/**`、向 `main` 发起拉取请求时都会触发验证。按提交号和运行号查验，不能用旧结果替代。

[返回部署与运维](README.md)
