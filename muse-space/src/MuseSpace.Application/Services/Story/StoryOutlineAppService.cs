using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Contracts.Outlines;
using MuseSpace.Domain.Entities;
using System.Text.Json;
using System.Text.RegularExpressions;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Application.Services.Story;

public sealed class StoryOutlineAppService
{
    private readonly IStoryOutlineRepository _outlineRepository;
    private readonly IChapterRepository _chapterRepository;
    private readonly IAgentSuggestionRepository _suggestionRepository;

    public StoryOutlineAppService(
        IStoryOutlineRepository outlineRepository,
        IChapterRepository chapterRepository,
        IAgentSuggestionRepository suggestionRepository)
    {
        _outlineRepository = outlineRepository;
        _chapterRepository = chapterRepository;
        _suggestionRepository = suggestionRepository;
    }

    public async Task<List<StoryOutlineResponse>> GetByProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var outlines = await _outlineRepository.GetByProjectAsync(projectId, cancellationToken);
        if (outlines.Count == 0)
            outlines = [await _outlineRepository.GetOrCreateDefaultAsync(projectId, cancellationToken)];

        var chapters = await _chapterRepository.GetByProjectAsync(projectId, cancellationToken);
        var chapterCounts = chapters
            .GroupBy(c => c.StoryOutlineId)
            .ToDictionary(g => g.Key, g => g.Count());

        return outlines.Select(o => ToResponse(o, chapterCounts.GetValueOrDefault(o.Id))).ToList();
    }

    public async Task<StoryOutlineResponse?> GetByIdAsync(
        Guid projectId,
        Guid outlineId,
        CancellationToken cancellationToken = default)
    {
        var outline = await _outlineRepository.GetByIdAsync(projectId, outlineId, cancellationToken);
        if (outline is null) return null;

        var chapters = await _chapterRepository.GetByProjectAsync(projectId, cancellationToken);
        var count = chapters.Count(c => c.StoryOutlineId == outline.Id);
        return ToResponse(outline, count);
    }

    public async Task<StoryOutlineResponse> CreateAsync(
        Guid projectId,
        CreateStoryOutlineRequest request,
        CancellationToken cancellationToken = default)
    {
        // 如果指定了 ChainId，自动计算 ChainIndex
        int chainIndex = 0;
        if (request.ChainId.HasValue)
        {
            var allOutlines = await _outlineRepository.GetByProjectAsync(projectId, cancellationToken);
            chainIndex = allOutlines.Count(o => o.ChainId == request.ChainId.Value) + 1;
        }

        var outline = new StoryOutline
        {
            Id = Guid.NewGuid(),
            StoryProjectId = projectId,
            Name = string.IsNullOrWhiteSpace(request.Name)
                ? BuildDefaultName(request.Mode)
                : request.Name.Trim(),
            Mode = ParseEnum(request.Mode, GenerationMode.Original),
            ChainId = request.ChainId,
            ChainIndex = chainIndex,
            PreviousOutlineId = request.PreviousOutlineId,
            SourceNovelId = request.SourceNovelId,
            SourceRangeStart = request.SourceRangeStart,
            SourceRangeEnd = request.SourceRangeEnd,
            BranchTopic = request.BranchTopic?.Trim(),
            ContinuationAnchor = request.ContinuationAnchor?.Trim(),
            DivergencePolicy = ParseEnum(request.DivergencePolicy, DivergencePolicy.SoftCanon),
            TargetChapterCount = request.TargetChapterCount,
            OutlineSummary = request.OutlineSummary?.Trim(),
            WriterVisible = request.WriterVisible,
            VolumesJson = SerializeVolumes(request.Volumes) ?? ParseVolumesFromText(request.OutlineSummary),
            IsDefault = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        await _outlineRepository.SaveAsync(projectId, outline, cancellationToken);
        return ToResponse(outline, 0);
    }

    public async Task<StoryOutlineResponse?> UpdateAsync(
        Guid projectId,
        Guid outlineId,
        UpdateStoryOutlineRequest request,
        CancellationToken cancellationToken = default)
    {
        var outline = await _outlineRepository.GetByIdAsync(projectId, outlineId, cancellationToken);
        if (outline is null) return null;

        if (!string.IsNullOrWhiteSpace(request.Name)) outline.Name = request.Name.Trim();
        if (!string.IsNullOrWhiteSpace(request.Mode))
            outline.Mode = ParseEnum(request.Mode, outline.Mode);
        if (request.SourceNovelId.HasValue) outline.SourceNovelId = request.SourceNovelId;
        if (request.SourceRangeStart.HasValue) outline.SourceRangeStart = request.SourceRangeStart;
        if (request.SourceRangeEnd.HasValue) outline.SourceRangeEnd = request.SourceRangeEnd;
        if (request.BranchTopic is not null) outline.BranchTopic = request.BranchTopic.Trim();
        if (request.ContinuationAnchor is not null) outline.ContinuationAnchor = request.ContinuationAnchor.Trim();
        if (!string.IsNullOrWhiteSpace(request.DivergencePolicy))
            outline.DivergencePolicy = ParseEnum(request.DivergencePolicy, outline.DivergencePolicy);
        if (request.TargetChapterCount.HasValue) outline.TargetChapterCount = request.TargetChapterCount;
        if (request.OutlineSummary is not null) outline.OutlineSummary = request.OutlineSummary.Trim();
        if (request.WriterVisible.HasValue) outline.WriterVisible = request.WriterVisible.Value;
        if (request.Volumes is not null) outline.VolumesJson = SerializeVolumes(request.Volumes);
        else if (string.IsNullOrWhiteSpace(outline.VolumesJson))
            outline.VolumesJson = ParseVolumesFromText(outline.OutlineSummary);

        await _outlineRepository.SaveAsync(projectId, outline, cancellationToken);

        var chapters = await _chapterRepository.GetByProjectAsync(projectId, cancellationToken);
        return ToResponse(outline, chapters.Count(c => c.StoryOutlineId == outline.Id));
    }

    public async Task<bool> DeleteAsync(
        Guid projectId,
        Guid outlineId,
        CancellationToken cancellationToken = default)
    {
        var outline = await _outlineRepository.GetByIdAsync(projectId, outlineId, cancellationToken);
        if (outline is null || outline.IsDefault) return false;

        // 1. 清理 AgentSuggestion 孤儿记录（无 FK 约束，不会 DB 级联）
        //    大纲规划建议以 TargetEntityId = outlineId 关联，删大纲时必须手动清理
        await _suggestionRepository.DeleteByTargetEntityIdAsync(outlineId, cancellationToken);

        // 2. 显式删除章节（确保顺序；DB CASCADE 也会处理，但显式调用更可控）
        //    章节删除后 DB 会级联删除：Scene、ChapterEvent（by ChapterId）
        //    大纲删除后 DB 会级联删除：ChapterEvent（by StoryOutlineId）、CanonFact、ChapterBatchDraftRun
        var chapters = await _chapterRepository.GetByOutlineAsync(projectId, outlineId, cancellationToken);
        if (chapters.Count > 0)
        {
            var chapterIds = chapters.Select(c => c.Id);
            await _chapterRepository.BatchDeleteAsync(projectId, chapterIds, cancellationToken);
        }

        // 3. 删除大纲本体（DB CASCADE 处理剩余关联：CanonFact、ChapterBatchDraftRun、ChapterEvent by OutlineId）
        await _outlineRepository.DeleteAsync(projectId, outlineId, cancellationToken);
        return true;
    }

    private static StoryOutlineResponse ToResponse(StoryOutline outline, int chapterCount)
        => new()
        {
            Id = outline.Id,
            StoryProjectId = outline.StoryProjectId,
            Name = outline.Name,
            Mode = outline.Mode.ToString(),
            ChainId = outline.ChainId,
            ChainIndex = outline.ChainIndex,
            PreviousOutlineId = outline.PreviousOutlineId,
            SourceNovelId = outline.SourceNovelId,
            SourceRangeStart = outline.SourceRangeStart,
            SourceRangeEnd = outline.SourceRangeEnd,
            BranchTopic = outline.BranchTopic,
            ContinuationAnchor = outline.ContinuationAnchor,
            DivergencePolicy = outline.DivergencePolicy.ToString(),
            TargetChapterCount = outline.TargetChapterCount,
            OutlineSummary = outline.OutlineSummary,
            WriterVisible = outline.WriterVisible,
            IsDefault = outline.IsDefault,
            CreatedAt = outline.CreatedAt,
            UpdatedAt = outline.UpdatedAt,
            ChapterCount = chapterCount,
            Volumes = DeserializeVolumes(outline.VolumesJson) is { Count: > 0 } v ? v : DeserializeVolumes(ParseVolumesFromText(outline.Name)),
        };

    private static readonly JsonSerializerOptions VolumeJsonOpts = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string? SerializeVolumes(List<OutlineVolumeDto>? volumes)
        => volumes is { Count: > 0 } ? JsonSerializer.Serialize(volumes, VolumeJsonOpts) : null;

    public static List<OutlineVolumeDto> DeserializeVolumes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<OutlineVolumeDto>>(json, VolumeJsonOpts) ?? []; }
        catch { return []; }
    }

    /// <summary>从大纲概要文本解析卷信息（"第一卷 标题 theme：…"等），解析不到返回 null，原文保留在概要中不丢。</summary>
    public static string? ParseVolumesFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var volumes = new List<OutlineVolumeDto>();
        var cn = new Dictionary<string,int>{{"一",1},{"二",2},{"三",3},{"四",4},{"五",5},{"六",6},{"七",7},{"八",8},{"九",9},{"十",10}};
        foreach (Match m in Regex.Matches(text, @"第([一二三四五六七八九十\d]+)卷[\s·:：\-]*(?<title>(?:(?!theme|主题)[^\n，,；;]){0,40})"))
        {
            var raw = m.Groups[1].Value;
            var num = int.TryParse(raw, out var n) ? n : cn.GetValueOrDefault(raw, volumes.Count + 1);
            var rest = text[(m.Index + m.Length)..];
            var themeMatch = Regex.Match(rest, @"(?:theme|主题)[：:]\s*(?<theme>[^\n，,；;]{1,80})", RegexOptions.IgnoreCase);
            volumes.Add(new OutlineVolumeDto { Number = num, Title = m.Groups["title"].Value.Trim(), Theme = themeMatch.Success ? themeMatch.Groups["theme"].Value.Trim() : string.Empty });
        }
        return SerializeVolumes(volumes);
    }

    private static TEnum ParseEnum<TEnum>(string? raw, TEnum fallback)
        where TEnum : struct
        => Enum.TryParse<TEnum>(raw, ignoreCase: true, out var value) ? value : fallback;

    private static string BuildDefaultName(string? mode)
        => ParseEnum(mode, GenerationMode.Original) switch
        {
            GenerationMode.ContinueFromOriginal => "原著续写",
            GenerationMode.SideStoryFromOriginal => "支线番外",
            GenerationMode.ExpandOrRewrite => "扩写改写",
            _ => "原创主线",
        };
}
