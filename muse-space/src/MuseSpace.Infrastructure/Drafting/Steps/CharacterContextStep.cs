using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-4 (Order=30): 加载角色卡——三层格式化 + 揭示等级裁剪。
/// 对应原 StoryContextBuilder 中的角色处理逻辑。
/// </summary>
public sealed class CharacterContextStep : IDraftPipelineStep
{
    public string Name => "CharacterContext";
    public int Order => 30;

    private readonly ICharacterRepository _characterRepo;
    private readonly ILogger<CharacterContextStep> _logger;

    public CharacterContextStep(ICharacterRepository characterRepo, ILogger<CharacterContextStep> logger)
    {
        _characterRepo = characterRepo;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;

        // 按大纲隔离角色
        var characters = await _characterRepo.GetByOutlineAsync(contract.OutlineId, ct);

        // 原创模式排除原著提取的角色
        if (contract.GenerationMode == GenerationMode.Original)
            characters = characters.Where(c => c.SourceNovelId == null).ToList();

        // 三层角色卡：精简(4) + 简述(8) + 点名(10)
        var keyCharIds = contract.RequiredCharacterIds;
        var keyCharacters = keyCharIds.Count > 0
            ? characters.Where(c => keyCharIds.Contains(c.Id)).Take(4).ToList()
            : characters.Take(4).ToList();

        var keyIdSet = keyCharacters.Select(c => c.Id).ToHashSet();
        var remaining = characters.Where(c => !keyIdSet.Contains(c.Id)).ToList();
        var briefCharacters = remaining.Take(8).ToList();
        var mentionCharacters = remaining.Skip(8).Take(10).ToList();

        if (contract.GenerationMode == GenerationMode.Original && contract.Disclosures is null)
        {
            var plan = new[] { contract.SceneGoal, contract.PlanSummary, contract.Conflict, contract.EmotionCurve }
                .Concat(contract.MustIncludePoints).OfType<string>().ToArray();
            var participants = characters.Where(c => !string.IsNullOrWhiteSpace(c.Name) &&
                (keyCharIds.Contains(c.Id) || plan.Any(p => p.Contains(c.Name, StringComparison.Ordinal))));
            var names = new List<string>();
            foreach (var person in participants)
            {
                names.Add(person.Name);
                if (string.IsNullOrWhiteSpace(person.ForbiddenBehaviors)) continue;
                if (!keyIdSet.Contains(person.Id) && !briefCharacters.Contains(person))
                    context.ReviewOnlyConstraints.Add($"【{person.Name}】行为限制：{person.ForbiddenBehaviors}");
                context.Trace?.MaterialNotes.Add($"请核对【{person.Name}】的角色禁令。旧卡仅供评审，必要的限制请写在章计划或角色边界中。");
            }
            context.OriginalEvidence["character_cards"] = names.Count == 0 ? "" :
                "计划涉及角色（不代表同时在场或互相认识）：" + string.Join("、", names);
        }

        var cards = new List<string>();
        var revealLevel = contract.AllowedRevealLevel;

        // 低揭示章节使用最小化格式
        if (revealLevel.HasValue && revealLevel.Value <= ChapterRevealLevel.ForeshadowOnly)
        {
            foreach (var person in keyCharacters.Concat(briefCharacters))
                if (!string.IsNullOrWhiteSpace(person.ForbiddenBehaviors))
                    context.ReviewOnlyConstraints.Add($"【{person.Name}】行为限制：{person.ForbiddenBehaviors}");
            cards.AddRange(keyCharacters.Select(FormatMinimal));
            cards.AddRange(briefCharacters.Select(FormatMinimal));
        }
        else
        {
            cards.AddRange(keyCharacters.Select(FormatFull));
            cards.AddRange(briefCharacters.Select(FormatBrief));
        }

        if (mentionCharacters.Count > 0)
        {
            cards.Add("其他在场角色：" + string.Join("、",
                mentionCharacters.Select(c => $"{c.Name}（{c.Role ?? "未定义"}）")));
        }

        context.PromptVariables["character_cards"] = string.Join("\n\n", cards);
        _logger.LogDebug("角色卡注入: key={Key}, brief={Brief}, mention={Mention}",
            keyCharacters.Count, briefCharacters.Count, mentionCharacters.Count);
        return true;
    }

    private static string FormatFull(Character c)
    {
        var parts = new List<string> { $"【{c.Name}】" };
        if (c.Age.HasValue) parts.Add($"{c.Age}岁");
        if (!string.IsNullOrWhiteSpace(c.Role)) parts.Add(c.Role);
        if (!string.IsNullOrWhiteSpace(c.PersonalitySummary)) parts.Add($"性格：{c.PersonalitySummary}");
        if (!string.IsNullOrWhiteSpace(c.SpeakingStyle)) parts.Add($"说话方式：{c.SpeakingStyle}");
        if (!string.IsNullOrWhiteSpace(c.ForbiddenBehaviors)) parts.Add($"禁止行为：{c.ForbiddenBehaviors}");
        if (!string.IsNullOrWhiteSpace(c.DialogueExamples)) parts.Add($"原著对话示例：{c.DialogueExamples}");
        return string.Join("；", parts);
    }

    private static string FormatBrief(Character c)
    {
        var parts = new List<string> { $"【{c.Name}】" };
        if (!string.IsNullOrWhiteSpace(c.Role)) parts.Add(c.Role);
        if (!string.IsNullOrWhiteSpace(c.ForbiddenBehaviors)) parts.Add($"禁止：{c.ForbiddenBehaviors}");
        return string.Join(" ‖ ", parts);
    }

    private static string FormatMinimal(Character c)
    {
        var parts = new List<string> { $"【{c.Name}】" };
        if (c.Age.HasValue) parts.Add($"{c.Age}岁");
        if (!string.IsNullOrWhiteSpace(c.Role)) parts.Add(c.Role);
        if (!string.IsNullOrWhiteSpace(c.PersonalitySummary))
        {
            var personality = c.PersonalitySummary.Length > 40
                ? c.PersonalitySummary[..40] + "…"
                : c.PersonalitySummary;
            parts.Add($"性格：{personality}");
        }
        return string.Join("；", parts);
    }
}
