namespace MuseSpace.Domain.Entities;

public class Character
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }

    /// <summary>
    /// 归属的大纲 ID。
    /// null = 原著角色池（项目级只读参考，由原著导入自动填充，不属于任何大纲）。
    /// 有值 = 已归属到某个具体大纲，各大纲独立隔离。
    /// </summary>
    public Guid? StoryOutlineId { get; set; }

    /// <summary>从哪部原著提取，null 表示原创手动添加。</summary>
    public Guid? SourceNovelId { get; set; }
    /// <summary>来源角色池原始 ID（从池引入大纲时写入）。null = 直接在大纲/池中新建。</summary>
    public Guid? SourcePoolCharacterId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? Age { get; set; }

    /// <summary>身份定位：主角/配角/反派/龙套/其他</summary>
    public string? Role { get; set; }
    public string? PersonalitySummary { get; set; }
    public string? Motivation { get; set; }
    public string? SpeakingStyle { get; set; }
    public string? ForbiddenBehaviors { get; set; }
    /// <summary>作者标记写手可见（角色卡注入写手）；未标记仅供评审。
    /// 默认不可见，须作者显式标记——背景角色卡不等于本章许可（与 DB 默认 false 一致）。</summary>
    public bool WriterVisible { get; set; }
    /// <summary>身份类型（自由标签，如 入梦者/村民/其他）；身份表权威字段。</summary>
    public string? IdentityType { get; set; }
    /// <summary>生死状态：Alive/Dead/Unknown。</summary>
    public string? LifeStatus { get; set; }
    public string? CurrentLocation { get; set; }
    /// <summary>作者锁定身份表后，生成流程不得自动修改身份字段。</summary>
    public bool IdentityLocked { get; set; }
    /// <summary>关系状态（自由文本，如「与唐果互相提防」）。状态机字段，变更经作者确认落表。</summary>
    public string? Relationships { get; set; }
    /// <summary>伤势状态（如「掌心烫伤」「重伤卧床」）。</summary>
    public string? InjuryState { get; set; }
    /// <summary>体温状态（如「36.5」「持续下降/手凉无白雾」）。</summary>
    public string? BodyTemperature { get; set; }
    /// <summary>立场（如「中立算账」「已站队沈默」）。</summary>
    public string? Stance { get; set; }
    /// <summary>弧光阶段（如「功能化→有私心→主动牺牲」当前所处）。</summary>
    public string? ArcStage { get; set; }
    /// <summary>最后出场章号。</summary>
    public int? LastAppearanceChapter { get; set; }
    /// <summary>标志动作/标志物（逗号分隔，如「贴着地面,笔记本」）。每人保留两次高光，超频评审提示替换。</summary>
    public string? SignatureActions { get; set; }
    /// <summary>价值观锚点（对手人物必填，如「账平村安，真相不如盼头」）。为空且为对手时评审提示未立。</summary>
    public string? ValuesAnchor { get; set; }
    public string? PublicSecrets { get; set; }
    public string? PrivateSecrets { get; set; }
    public string? CurrentState { get; set; }
    public string? Tags { get; set; }
    /// <summary>
    /// 从原著中提取的代表性对话示例（2-3 句），格式：「...」「...」。
    /// 用于在生成草稿时为 LLM 提供角色声音参考。仅对原著提取角色有效。
    /// </summary>
    public string? DialogueExamples { get; set; }
}
