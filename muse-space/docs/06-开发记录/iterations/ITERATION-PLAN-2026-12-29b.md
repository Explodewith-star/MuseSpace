# 正式生产前迭代（云端副本，待负责人 review，未推送未部署生产）

基线 codex-staging 4c2cf6e + Unix socket + 上轮四件修复/身份表/字数强制（60 文件）。
约束：保留 socket、api.env/顶栏模型/模型桥不动、不 push、不部署生产、不动现有定稿数据。
每件：作者受阻之处 / 暂缓影响 / 最小验证（验收用例证据 fix-verify2/）。

## 1. 规则锁表
- 受阻：24 章规则反复引用靠人盯必吃书。暂缓：正式版生成即埋设定矛盾。
- 方案：复用现有 WorldRule 实体扩展为规则锁表（已有注入/评审/CRUD/UI 通道，不另建重复实体）：
  新增 RuleKind(World/Truth)、Boundary、Exceptions、IsLocked、ForbiddenPhrases（确定性硬违规词，逗号分隔）。
  Truth 规则强制 WriterVisible=false（服务层拦截）；锁定+写手可见规则注入优先排序、预算优先；
  评审：SemanticJudge 确定性 rule_compliance 维度（ForbiddenPhrases 命中=blocker 引原文句）+
  评审 prompt 增规则逐条核对指令（reviewContext 含全量规则）。
- 最小验证：故意违规文本（村民说出自己已死类短语）被 rule_compliance 拦下并指出规则名；合规文本不误报。

## 2. 跨章复用检测
- 受阻：篇幅翻三倍复用翻三倍。暂缓：模板腔靠人肉数。
- 方案：RepetitionDetector 纯确定性：4-8 字 n-gram 频次（句内、去标点），排除人名/地名白名单与
  含白名单的片段，阈值=max(4, 章数×0.5) 次且跨≥3 章；结果附评审 ProgramChecks 建议级不阻断；
  独立 API 可对项目全部定稿跑。子串去重只报最长片段。
- 最小验证：对第二轮八章定稿跑，检出「没有白雾」类高频、不误报人名。

## 3. 人物状态机
- 受阻：24 章配角弧光/伤势/体温前后不一致。暂缓：人物状态回暖穿帮。
- 方案：Character 扩展 Relationships/InjuryState/BodyTemperature/Stance/ArcStage/LastAppearanceChapter；
  状态快照只注入本章出场人物（CharacterContextStep participants）；一致性检测扩展状态矛盾
  （体温低却哈气白雾、重伤却健步如飞类确定性短语）；状态变更沿用 AgentSuggestion 待确认通道
  （一致性 job 已产出 Pending 建议，作者确认落表，不自动写）。
- 最小验证：体温递减设定后写手 prompt 含当前值；回暖文本被检测器报矛盾。

## 4. 伏笔生命周期
- 受阻：埋线密度高靠手记必漏。暂缓：伏笔烂尾/逾期无人知。
- 方案：PlotThread 已有 ExpectedResolveByChapterNumber/Status/PlantedInChapterId，补
  PlantedChapterNumber/PayoffEvidence；FactContextStep 注入时标注本章应回收/已逾期；
  评审 ProgramChecks 逾期报警（建议级）；回收核对：PaidOff 必须有 PayoffEvidence（服务层校验）。
- 最小验证：预计第10章回收伏笔在第10章上下文出现「本章应回收」；第11章未回收报警。

## 共同
- Schema: ProductionReadinessSchema production_readiness_v1 幂等 ALTER/CREATE，注册到迁移服务。
- 后端构建 0 错误、前端 vue-tsc 通过、verify-harness 扩展断言全 PASS、证据 fix-verify2/。
- 集成：rsync 到 musespace-code（保留 socket/api.env），重建重启，健康检查+项目定稿抽查不变。
