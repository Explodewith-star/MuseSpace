# 首章原始草稿：隔离预置与独立一次计量

此目录不会随 API 启动自动建库、配额、派发或发送。迁移只用于**新的独立计量数据库**。表、函数和三个 NOLOGIN 角色皆新建；角色名属 PostgreSQL 集群全局，同名即回滚，不自动接管。不要在普通业务库、已有模型网关或旧台账运行。迁移由受信 DBA 在独立库事务内操作，计量对象属于专用非超级用户 owner；不要给运行时账号开 owner、CREATEROLE 或表写权。

|身份|权限|
|---|---|
|计量 DBA/签发人|在隔离计量库审核并写入唯一 grant；无公开签发 API，不在 Git 保存真实值|
|预置用计量登录|只继承 `first_case_meter_reader`；只调用 `read_one_writer`，不得单独或间接写表、占用、结算|
|API 专用计量登录|只继承 `first_case_meter_writer`；只能读该许可、申领意图、结算或标不确定，不能自行签发|
|业务库预置登录|独立非 owner；指定业务表 SELECT、目标行锁所需的列级 UPDATE（例如各目标表 Id 列），仅 background_tasks 需要 INSERT；不给其它业务写权。不与计量登录共用|

**顺序。** 用户通过产品建原创项目、唯一默认大纲和计划中的空白第一章。由受信操作者提前分配 manifest/run/task/request ID，但不插入任务；固定材料可见性、空章版本及大纲 UTC ticks，将只读 manifest 和受信哈希 pin 配给试点 API 与预置进程。批准路由的专用密钥不传给预置命令，它仅使用可信配置负责人准备的 SHA-256 来绑定许可，不读取真实 key。将仅一行、只属本 writer 的 grant 配置为相同 storage/batch/route proof、run/task/owner/project/chapter/projection、目标模型、目标 URL、凭据摘要、输出上限与有效期。每批、每任务、每 run 各唯一。成本字段是本次保留额的正数输入和签发侧技术容量校验，不是 Leo 的人工总预算、实际账单估算或供应商硬限额。不向表角色授予任何修改额度权限。

**操作入口。** 在运维端用受保护进程环境/挂载提供下面的配置，不放到命令行、仓库、审计输出或聊天里。不要把 writer key 或常规 API 配置整个复制给操作者。

- 启用：`MUSESPACE_ENABLE_ORIGINAL_DRAFT_PROVISION=1`（未显式设置时命令拒绝，正常 web 启动不调用命令）。
- 固定材料：`MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_MANIFEST`、`MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_SHA256`。
- 配置：`MUSESPACE_PROVISION_APP_DSN`、`MUSESPACE_PROVISION_METER_READER_DSN`、`MUSESPACE_PROVISION_STORAGE_ID`、`MUSESPACE_PROVISION_BATCH_ID`、`MUSESPACE_PROVISION_ROUTE_SHA256`、`MUSESPACE_PROVISION_CREDENTIAL_SHA256`、`MUSESPACE_PROVISION_MODEL` 与 `MUSESPACE_PROVISION_TARGET`。两库与用户名均须不同；TCP 使用 VerifyFull。
- 执行 `dotnet MuseSpace.Api.dll --provision-original-draft`。只输出固定状态；0 = 与本 manifest 匹配的新鲜 Pending 预置成功或同任务回读，2 = 停止。异常或提交回执不确定时只核对原 ID；绝不创建新 ID、自动补额度、重新发送或转普通生成。过期或有已有候选/作业/活动即挡住。
- 任务的五分钟新鲜期从业务库写记录开始。预置成功**不证明 API 已配置同一组库/模型或能生成**。正式单次发送前，用同一版本、同一用户在实际试点 API 无 taskId 只读查询必须为 ready；带原 taskId 的查询 Pending 应为 held。任一未满足不得发送。后续读取 owner 的同一任务记录，非该用户或不匹配的版本不展示原文；不把提示词或操作元数据给盲审者。

**计量边界。** 一组已绑定许可只能由 writer/slot 1 申领。持久事务提交意图后才可发；丢失提交确认时不补发。按原 attempt 和绑定记录确定或不确定回执；不确定仍占位，不得自动释放。单次隔离验证见 [数据库契约](../../tests/FirstCaseMeter/contract.sql) 与 [CLI/并发回归](../../tests/FirstCaseMeter/smoke.py)。脚本仅启动自己创建的本地 TLS/SCRAM PostgreSQL 实例；需已安装 PG17+pgvector、OpenSSL、.NET 10 与 Python3，在仓库内先构建 API 和 tests/FirstCaseMeter/seed，再运行 python3 smoke.py。解包版 PG 用 `MUSE_TEST_PG_SHARE` 指明与该版本匹配的 share 目录。测试不接触真实模型。隔离通过不是发布许可或产品成品验收。

## 受限首稿 POST 慢响应与断线回归

普通 API 保持 Nginx 120 秒空闲读超时。仅精确的首稿试点路由使用 210 秒 Nginx 空闲读超时，禁止上游重试；受限浏览器 POST 225 秒，写手上限仍为 180 秒。HTTP 请求取消只影响认领前，持久认领后给服务端一次受限的 195 秒执行窗口，另有短时的原任务读回及标记不确定。浏览器或代理断线不等于取消已受理调用，不重发，按同一任务 ID 检查。失败回读不泄露部分正文；如果服务本身中止，未结清意图继续占槽，不能因服务重启重新发送。

隔离回归使用 Chromium、Nginx、真实 MVC 与临时 TLS PostgreSQL（含 pgvector），只用合成账号和进程内假 SSE 传输。需安装 Python Playwright、准备本机 Chromium 和 Nginx 可执行文件；不启动常驻服务。仓库根执行：

```sh
dotnet build muse-space/tests/FirstCaseMeter/seed/Seed.csproj
dotnet build muse-space/tests/FirstCaseMeter/http/Fixture.csproj
MUSE_TEST_NGINX=/path/to/nginx MUSE_TEST_CHROMIUM=/path/to/chromium \
  python3 -B muse-space/tests/FirstCaseMeter/slow_http.py
```

回归按 1:60 缩尺代理和浏览器计时，用 2.4 秒假响应验证旧代理超时、专用路由慢成功、断线后同任务可读回和缺终止回执只挂起，不运行完整 Vue 页面或生产 TLS；不能代替实名产品实操、真实模型质量或发布验收。
