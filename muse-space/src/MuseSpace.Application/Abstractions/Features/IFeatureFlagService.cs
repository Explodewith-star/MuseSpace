using MuseSpace.Domain.Entities;

namespace MuseSpace.Application.Abstractions.Features;

/// <summary>
/// 内置 Feature Flag Key 常量。所有自动链路类 Job 都应通过这些 key 控制开/关。
/// </summary>
public static class FeatureFlagKeys
{
    /// <summary>草稿生成后是否自动跑角色一致性检查。</summary>
    public const string AutoCharacterConsistency = "auto-character-consistency";

    /// <summary>草稿生成后是否自动扫描伏笔线索。</summary>
    public const string AutoPlotThreadTracking = "auto-plot-thread-tracking";

    /// <summary>原著导入后是否自动提取候选资产（角色/世界观/文风）。</summary>
    public const string AutoExtractNovelAssets = "auto-extract-novel-assets";

    /// <summary>批量章节草稿生成总开关。</summary>
    public const string BatchDraftEnabled = "batch-draft-enabled";

    /// <summary>草稿生成后是否自动抽取章节事件（Module D 时间线）。</summary>
    public const string AutoChapterEventExtraction = "auto-chapter-event-extraction";

    /// <summary>草稿生成后是否自动抽取 Canon 固定事实（Module D 状态真相）。</summary>
    public const string AutoCanonFactExtraction = "auto-canon-fact-extraction";

    /// <summary>原著导入完成后是否自动生成结局摘要与角色末态快照（Module E+）。</summary>
    public const string AutoNovelEndingSummary = "auto-novel-ending-summary";

    /// <summary>RE S4-3: 草稿完成后是否自动跑文风一致性检查。</summary>
    public const string AutoStyleConsistency = "auto-style-consistency";

    /// <summary>RE S4-3: 是否自动生成章节写作计划字段。</summary>
    public const string AutoChapterPlan = "auto-chapter-plan";
}

/// <summary>
/// 功能开关服务。读取带本地缓存（30 秒），写入立即失效缓存。
/// </summary>
public interface IFeatureFlagService
{
    /// <summary>查询某 flag 是否开启；不存在时返回 defaultValue。</summary>
    Task<bool> IsEnabledAsync(string key, bool defaultValue = false, CancellationToken ct = default);

    /// <summary>列出全部 flag。</summary>
    Task<List<FeatureFlag>> ListAsync(CancellationToken ct = default);

    /// <summary>开启或关闭某 flag；不存在则创建。</summary>
    Task UpsertAsync(string key, bool isEnabled, string? description = null, CancellationToken ct = default);
}
