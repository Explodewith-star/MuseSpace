# MuseSpace 产品优化三项（2026-12-30，云端副本本地，未推仓库）

> 京京拍板可靠标准方案：全部确定性检测、建议级不阻断、无 schema 变更、不动正式版/第二案定稿正文、
> 模型桥与顶栏模型显示不动。时间均为 UTC（CST=UTC+8）。

## ① 规则预埋校验
- `RulePreembeddingDetector`（ProductionDetectors.cs）：规则显形（锚点+解释标记句，或标题原文）
  之前须有物象埋点（锚点先出现且不解释）。锚点来源：规则描述/边界登记「物象：X、Y」＞引号术语＞标题分段+子词。
- 进评审：WorldRuleContextStep 填充 RuleAnchors → SemanticJudge ProgramChecks【规则预埋】（仅本章显形且缺埋点时）。
- 一致性产出：GET /api/projects/{id}/repetition 新增 rulePreembedding（全案定稿只读分析，不写建议表）。
- 真实回放 03:14：第二案评估 4/7 条锁定规则全部已埋点（排期即生死簿 显形4/埋1、时钟倒走 4/3、
  被看见即被排期 12/4、借执念与体温代价 19/1）；正式版 3/7 全已埋点。其余规则未检出显形句，
  作者在规则描述登记「物象：」可提高覆盖。

## ② 解释对白检测
- `ExpositoryDialogueDetector`：长对白≥80字 / 规则复述（≥40字且规则标记≥2）/ 主题句（格言标记），
  逐章密度=标记对白字数/对白总字数；标记≥2条或密度>35% 提示。
- 进评审 ProgramChecks【解释对白】+ API expositoryDialogue。
- 真实回放 03:13：第二案 7 章有标记、5 章需注意、共19条（第10章4条占46%最高）；
  正式版 10 章有标记、5 章需注意、共17条（第15章占43%）。

## ③ 神秘压迫感检查清单进评审
- `MysteryPressureChecklist` 七项：鬼神秘留白 / 压迫三源（环境·规则·人心）/ 退路封死 / 倒计时 / 代价可见，
  带证据计数与改法；恐怖场景才启用。评审提示词同步写入清单（建议级、不得单独降分），
  确定性结果进 ProgramChecks【神秘压迫感】+ API mysteryPressure。
- 真实回放 03:24：第二案均分 4.6/7、满分1/20，未满足分布 退路封死15/环境14/鬼留白7/代价6/倒计时5/规则1；
  正式版均分 3.7/7、满分0/21，倒计时18/环境16/退路15 最弱。标记词法有同义漏检，作提示不作定论。

## 前端
- 章节页顶部「生产检查」面板（ProductionChecksPanel.vue + api/productionChecks.ts），
  三栏展示上述结果与原文证据，默认折叠只显摘要。

## 验证（带时间 UTC）
- 03:11 后端 build 0 错误；03:12 测试工程 build 0 错误；03:12/03:14 独立 harness 9/9 PASS
  （新增单测 Iteration20261230Tests 8 项，testhost 本机挂起为已知问题，以 harness 实跑替代）。
- 03:13 前端 vue-tsc+vite build 通过；重启 api/web 后 5173/5142 均 200。
- 03:15 VM 替换致三服务停机，03:21 restore.sh 拉起 postgres/api/web + 模型桥 8790 恢复监听。
- 03:22/03:24 headless Chromium 真实用户路径验收（项目列表→第二案→章节页→展开面板），
  截图 deploy/frontend-acceptance/13/14/15-production-checks-*.png；摘要「规则预埋缺失 0/4 ·
  解释对白需注意 5 章 · 神秘压迫感未满 19/20 章」。
- 正式版定稿指纹前后一致 sha256 4bfa876d…f057（24章）。第二案指纹窗口内变化
  （c594953b…→d4454491…），本任务全程只读、未写正文，系并发微调所致，待负责人确认。
- 未推仓库；未提交的 socket 模型桥改动（ServiceCollectionExtensions.cs）原样保留。
