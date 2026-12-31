# 迭代清单 P0+P1（云端副本，未推仓库）

> 2026-12-29 按《MuseSpace迭代清单-2026-12-29》完成 P0-1~P0-3、P1-1~P1-5，P2 未做。
> 约束遵守：不推仓库、不动正式版定稿、不改顶栏模型显示、模型桥不动。

## P0-1 复用检测升级
- RepetitionDetector 扩到 3–8 字：3 字标志物阈值 max(10,章数×0.75)+功能词过滤，人名/地名白名单（含被包含片段）不报。
- 人物卡新增 SignatureActions（标志动作/标志物，逗号分隔）；SignatureActionDetector 超两次高光预算提示，含人名归属计数。
- 评审 ProgramChecks 汇总跨章复用 top5 + 标志动作超频；Repetition API 增加 signatureOveruse。
- 验收回放（润色前稿 24 章）：笔记本×46、贴着地面×14、在本子上×15 检出，人名不误报；润色后定稿笔记本已降至阈值下。

## P0-2 节奏预警
- 章计划新增 PlanEventTags（死亡/高潮/清算…）+ EventMechanism（死亡机制）；标签缺失从章纲文本推断。
- RhythmDetector：同类间隔<3 章、6 章内三死、机制关键词同构，建议级进评审（只提示本章邻近）。
- 回放 18/20/22：死亡过密+三梁同构（梁）+间隔预警均标出。

## P0-3 反派持续性
- 人物卡新增 ValuesAnchor（价值观锚点）；对手（Role 反派/对手或 Stance 对立/敌对）锚点未立或连续≥4 章未出场，评审提示。
- 价值观/标志动作注入写手状态快照。回放：钱万贯第 13 章锚点为空被提示，立锚后不报。

## P1-1 默认大纲记忆
- 当前创作大纲跨页共享+按项目 localStorage 持久化；Canon/伏笔（useOutlineSelector）、大纲页接入，
  章节/人物页恢复持久化。无记录时优先有章节大纲，不落内置空大纲。

## P1-2 Canon 中文化
- 表单标签/占位/校验文案中文（事实标识/事实取值/可信度），内部键名不变，中文取值可直接填。

## P1-3 手工定稿自动抽取
- 手工定稿保存（UpdateAsync FinalText 变更）确定性抽取事件/Canon/伏笔候选，
  生成 ManualFinalExtraction 待确认建议（同稿不重复）；建议页一键确认落表（去重），不自动写正式资料。
- scratch 项目全链路验证后已删除。

## P1-4 AI 异常态提示
- failureGuidance：失败码→中文原因+自救路径，显示在章节任务区；顶栏模型显示未动。

## P1-5 误报调优与硬冲突阻断
- 身份硬冲突（翻转/已死复活）进评审 identity_compliance 阻断维度；疑似死亡仍只待确认。
- 人物状态矛盾升 state_compliance 阻断；规则/计数原已阻断；复用/节奏/反派保持建议级。
- 误报守卫：身份否定/假装语境、复活梦境语境、状态否定语境不报；3 字复用功能词过滤。

## Schema
- iteration_p0_v1 幂等 ALTER：characters.SignatureActions/ValuesAnchor、chapters.PlanEventTags/EventMechanism。

## 验证
- 后端构建 0 错误；前端 vue-tsc 通过、vite build 通过。
- 单元测试新增 IterationP0Tests/IterationP1Tests（testhost 本机挂起，改独立 harness 实跑 27 项断言全 PASS，含回放）。
- 集成重启三服务+模型桥健康；正式版 24 章定稿指纹与基线逐字一致。

## 今晚四件（2026-12-29 夜，本地分支 local/tonight-20261229，未推送）
- 日常备份：deploy/backup.sh（pg_dump -Fc、7日+4周、双份700、临时库演练、backup-status.json告警），systemd timer 每日03:30 Asia/Shanghai，restore.sh 重建定时。
- 78文件整理：五组逻辑提交（后端地基/生成修复/P0P1/前端八项关系图/文档）+卷+四操作+EF迁移共8提交；排除 .storage-id/密钥/桥接socket；ALTER 转幂等 EF 迁移 CloudIteration20261229，双路径临时库验证通过；推送风险单在 deploy/push-risk-2026-12-29.md，待 Leo 拍板。
- 卷信息保留：story_outlines.VolumesJson 幂等ALTER，大纲建议导入解析卷序/标题/theme/起止章落库，前端大纲页卷分组展示，旧项目兼容。
- 四操作：状态机枚举单向落库+幂等键+乐观锁+审计trace，四API（重查/安全重试/恢复已存/确认失败重生成），章节详情四按钮按状态启用，故障注入四形态自测通过。
- testhost 本机挂起复现（90s/300s），以 harness 8/8+API故障注入替代，CI 需盯。
