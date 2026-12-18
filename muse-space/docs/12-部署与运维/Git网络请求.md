# 生产服务器的 Git 网络请求

生产服务器发起 `git ls-remote`、`git fetch` 或 `git pull` 等 **Git 网络请求**时，使用规定的代理，通过仓库专用入口按次执行。`git status`、`git rev-parse` 和 `git merge` 等本地操作不走代理。

代理只对本次 Git 网络请求生效，不修改全局网络配置，不关闭 TLS 校验。订阅地址和凭据不写入仓库、示例或日志。

Docker 从 GHCR 下载镜像不是 Git 网络请求，不会继承 Git 的代理配置。发布时单独验证镜像下载。
