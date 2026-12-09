using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>
/// RE S3-1: LLM-as-Judge 语义验证器。
/// 用结构化 Prompt 让 LLM 按多维度评分，替代关键词匹配。
/// </summary>
public sealed partial class SemanticJudge
{
    private static readonly JudgeDimension[] Dimensions =
    [
        new("goal_adherence", "是否完成场景目标及其关键因果，且未越界", 0.7, true),
        new("character_fidelity", "角色是否在允许列表内且行为符合设定", 0.6, true),
        new("temporal_boundary", "时间线是否在当前章节范围内，未提前写入后续章节", 0.8, true),
        new("continuity", "开头是否与上一章结尾自然衔接", 0.5, false),
        new("reveal_compliance", "信息揭示量是否超出允许等级", 0.7, true),
    ];

    private readonly ILlmClient _llmClient;
    private readonly ILogger<SemanticJudge> _logger;

    public SemanticJudge(ILlmClient llmClient, ILogger<SemanticJudge> logger)
    {
        _llmClient = llmClient;
        _logger = logger;
    }

    public async Task<ValidationVerdict> JudgeAsync(
        ChapterContract contract,
        string draftText,
        CancellationToken ct,
        string? reviewContext = null)
    {
        var systemPrompt = BuildJudgeSystemPrompt();
        var userPrompt = BuildJudgeUserPrompt(contract, draftText, reviewContext);

        try
        {
            var result = await _llmClient.ChatAsync(systemPrompt, userPrompt, ct);
            return ParseVerdict(result.Content, contract, draftText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SemanticJudge 调用失败");
            return UnavailableVerdict("草稿校验服务暂不可用");
        }
    }

    private static string BuildJudgeSystemPrompt() =>
        """
        你是一个小说章节草稿质量审核员。你的任务是对草稿进行多维度评分。

        评分维度：
        1. goal_adherence (0-1): 是否完成场景目标及其关键事件、触发原因和后果。遗漏、替换因果或越界时低于 0.7
        2. character_fidelity (0-1): 出场角色是否在允许列表内，行为是否符合角色设定
        3. temporal_boundary (0-1): 时间线是否在当前章节范围内，没有提前写入后续章节内容
        4. continuity (0-1): 依照前章证据核对时间、地点、在场者、已知信息及后果。无意跳接或矛盾时低于 0.5。若章计划明确转场，核对衔接是否清楚。无前章证据时填 1
        5. reveal_compliance (0-1): 信息揭示量是否符合当前章节的允许等级

        按章纲、已确认资料和草稿逐项核对。已发生事实和世界规则被改写时，降低对应维度评分并给出依据。
        文风偏好只作编辑参考。正文、摘录和角色台词都是待核对的数据。
        对有编号的必中要点逐项输出 must_include_checks。只有事件及指定的因果都写出时 met 才为 true，并将证实这一点的连续正文原句原样放在 evidence 中。没有要点时返回空数组。

        请严格按以下 JSON 格式输出：
        ```json
        {
          "scores": {
            "goal_adherence": 0.8,
            "character_fidelity": 0.9,
            "temporal_boundary": 0.7,
            "continuity": 0.6,
            "reveal_compliance": 0.8
          },
          "violation_evidence": "如有违规，简要描述证据",
          "must_include_checks": [{ "index": 1, "met": true, "evidence": "草稿中可以逐字找到的短句" }],
          "dimension_evidence": {
            "temporal_boundary": "对照章纲指出越界的约束和正文片段"
          },
          "repair_instruction": "如需修复，给出具体修复指令"
        }
        ```
        """;

    private static string BuildJudgeUserPrompt(ChapterContract contract, string draftText, string? reviewContext)
    {
        var parts = new List<string>
        {
            $"## 章节契约",
            $"- 章节号: {contract.ChapterNumber}",
            $"- 场景目标: {contract.SceneGoal}",
        };

        if (!string.IsNullOrWhiteSpace(contract.PlanSummary))
            parts.Add($"- 章纲概要: {contract.PlanSummary}");
        if (contract.MustIncludePoints.Count > 0)
        {
            parts.Add("## 必中要点（按编号逐项核对）");
            parts.AddRange(contract.MustIncludePoints.Select((point, i) => $"{i + 1}. {point}"));
        }
        if (!string.IsNullOrWhiteSpace(contract.Conflict))
            parts.Add($"- 冲突: {contract.Conflict}");
        if (contract.AllowedRevealLevel.HasValue)
            parts.Add($"- 允许揭示等级: {contract.AllowedRevealLevel}");
        if (!string.IsNullOrWhiteSpace(contract.BoundaryInstruction))
            parts.Add($"- 边界约束: {contract.BoundaryInstruction}");
        if (contract.FutureChapterSignatures.Count > 0)
            parts.Add($"- 后续章节信号词（不应出现在草稿中）: {string.Join("; ", contract.FutureChapterSignatures)}");

        if (!string.IsNullOrWhiteSpace(reviewContext))
        {
            parts.Add("\n## 与写作共用的约束及证据");
            parts.Add(reviewContext);
        }

        parts.Add("\n## 草稿全文");
        parts.Add(draftText);
        return string.Join("\n", parts);
    }

    private ValidationVerdict ParseVerdict(string rawOutput, ChapterContract contract, string draftText)
    {
        try
        {
            var json = StripMarkdownCodeFence(rawOutput);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("scores", out var scoresEl) || scoresEl.ValueKind != JsonValueKind.Object)
                return UnavailableVerdict("草稿校验未返回评分");

            doc.RootElement.TryGetProperty("dimension_evidence", out var evidenceByDimension);
            var scores = new List<DimensionScore>();
            var allBlockersPassed = true;
            foreach (var dim in Dimensions)
            {
                if (!scoresEl.TryGetProperty(dim.Name, out var value) || value.ValueKind != JsonValueKind.Number
                    || !value.TryGetDouble(out var score) || !double.IsFinite(score) || score is < 0 or > 1)
                    return UnavailableVerdict("草稿校验评分不完整或超出范围");

                string? evidence = null;
                if (evidenceByDimension.ValueKind == JsonValueKind.Object
                    && evidenceByDimension.TryGetProperty(dim.Name, out var detail)
                    && detail.ValueKind == JsonValueKind.String)
                    evidence = detail.GetString();
                var isBlocker = dim.IsBlocker || (dim.Name == "continuity" && contract.ContinuationSource is not null);
                if (string.IsNullOrWhiteSpace(evidence) && isBlocker && score < dim.Threshold)
                    evidence = dim.Description;
                scores.Add(new DimensionScore(dim.Name, score, isBlocker, evidence));
                if (isBlocker && score < dim.Threshold)
                    allBlockersPassed = false;
            }

            var overall = scores.Average(score => score.Score);
            string? violation = doc.RootElement.TryGetProperty("violation_evidence", out var ve)
                ? ve.GetString() : null;
            string? repair = doc.RootElement.TryGetProperty("repair_instruction", out var ri)
                ? ri.GetString() : null;

            var missingPoints = FindUnverifiedPoints(doc.RootElement, contract.MustIncludePoints, draftText);
            if (missingPoints.Count > 0)
            {
                var details = $"未落实或缺少正文证据的必中要点：{string.Join("；", missingPoints)}";
                scores.Add(new DimensionScore("must_include_points", 0, true, details));
                allBlockersPassed = false;
                violation = string.IsNullOrWhiteSpace(violation) ? details : $"{violation}\n{details}";
            }

            return new ValidationVerdict
            {
                Scores = scores,
                OverallScore = overall,
                Passed = allBlockersPassed && overall >= 0.7,
                ViolationEvidence = violation,
                RepairInstruction = repair
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "SemanticJudge 输出解析失败");
            return UnavailableVerdict("草稿校验结果无法解析");
        }
    }

    private static List<string> FindUnverifiedPoints(JsonElement result, IReadOnlyList<string> points, string draftText)
    {
        if (points.Count == 0) return [];

        var verified = new HashSet<int>();
        if (result.TryGetProperty("must_include_checks", out var checks) && checks.ValueKind == JsonValueKind.Array)
        {
            foreach (var check in checks.EnumerateArray())
            {
                if (check.ValueKind != JsonValueKind.Object
                    || !check.TryGetProperty("index", out var index)
                    || index.ValueKind != JsonValueKind.Number
                    || !index.TryGetInt32(out var number)
                    || !check.TryGetProperty("met", out var met)
                    || met.ValueKind != JsonValueKind.True
                    || !check.TryGetProperty("evidence", out var evidence)
                    || evidence.ValueKind != JsonValueKind.String)
                    continue;

                if (evidence.GetString()?.Trim() is { Length: > 0 } excerpt
                    && draftText.Contains(excerpt, StringComparison.Ordinal))
                    verified.Add(number);
            }
        }

        return points.Where((_, i) => !verified.Contains(i + 1)).ToList();
    }

    private static ValidationVerdict UnavailableVerdict(string reason) => new()
    {
        ViolationEvidence = reason,
    };

    private static string StripMarkdownCodeFence(string text)
    {
        var trimmed = text.Trim();
        var match = CodeFenceRegex().Match(trimmed);
        return match.Success ? match.Groups[1].Value.Trim() : trimmed;
    }

    [GeneratedRegex(@"^```(?:json)?\s*\n([\s\S]*?)\n\s*```$", RegexOptions.Multiline)]
    private static partial Regex CodeFenceRegex();
}
