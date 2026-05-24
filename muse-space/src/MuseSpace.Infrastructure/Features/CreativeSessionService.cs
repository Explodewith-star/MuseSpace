using System.Runtime.CompilerServices;
using System.Text;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Features;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Features;

/// <summary>
/// 创作引导会话服务实现。
/// 管理多轮对话历史、构建项目上下文快照、流式 LLM 调用以及确认触发大纲规划 Job。
/// </summary>
public sealed class CreativeSessionService : ICreativeSessionService
{
    /// <summary>单条 assistant 回复最大字符数，防止 LLM 超长输出写爆 DB。</summary>
    private const int MaxMessageChars = 8_000;

    /// <summary>传给 LLM 的最大历史消息条数（系统提示之外），防止 context 超长。</summary>
    private const int MaxHistoryMessages = 28;

    private const string ReadyToConfirmMarker = "[[READY_TO_CONFIRM]]";

    private readonly MuseSpaceDbContext _db;
    private readonly ILlmClient _llmClient;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly ILogger<CreativeSessionService> _logger;

    public CreativeSessionService(
        MuseSpaceDbContext db,
        ILlmClient llmClient,
        IBackgroundJobClient backgroundJobs,
        ILogger<CreativeSessionService> logger)
    {
        _db = db;
        _llmClient = llmClient;
        _backgroundJobs = backgroundJobs;
        _logger = logger;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // StartSessionAsync
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<CreativeSession> StartSessionAsync(
        Guid projectId,
        Guid? storyOutlineId,
        Guid? userId,
        CancellationToken ct = default)
    {
        var systemPrompt = await BuildSystemPromptAsync(projectId, storyOutlineId, ct);

        var session = new CreativeSession
        {
            StoryProjectId = projectId,
            StoryOutlineId = storyOutlineId,
            UserId = userId,
            Status = CreativeSessionStatus.Active,
            Type = CreativeSessionType.OutlinePlanning,
            SystemPrompt = systemPrompt,
        };

        // 写入初始问候消息（assistant 角色）
        var greeting = new CreativeSessionMessage
        {
            SessionId = session.Id,
            Role = "assistant",
            Content = "你好！我是你的创作引导助手，已了解了你的项目背景。\n\n" +
                      "你今天想规划哪部分的剧情？可以先聊聊你的大致想法，" +
                      "哪怕只是一个模糊的感觉或情绪氛围也没关系。😊",
            Purpose = MessagePurpose.Chat,
        };
        session.Messages.Add(greeting);

        _db.CreativeSessions.Add(session);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("CreativeSession {SessionId} started for project {ProjectId}",
            session.Id, projectId);

        return session;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // GetSessionAsync
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<CreativeSession?> GetSessionAsync(
        Guid sessionId,
        Guid projectId,
        CancellationToken ct = default)
    {
        return await _db.CreativeSessions
            .Include(s => s.Messages.OrderBy(m => m.CreatedAt))
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.StoryProjectId == projectId, ct);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // SendMessageStreamAsync
    // ──────────────────────────────────────────────────────────────────────────

    public async IAsyncEnumerable<string> SendMessageStreamAsync(
        Guid sessionId,
        string userContent,
        Action<Guid, bool>? onDone = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // 1. 读取会话 + 历史（最多 MaxHistoryMessages 条，防止 context 超长）
        var session = await _db.CreativeSessions
            .Include(s => s.Messages.OrderBy(m => m.CreatedAt))
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new InvalidOperationException($"CreativeSession {sessionId} not found.");

        if (session.Status != CreativeSessionStatus.Active)
            throw new InvalidOperationException($"CreativeSession {sessionId} is not active (status={session.Status}).");

        // 2. 持久化用户消息
        var userMsg = new CreativeSessionMessage
        {
            SessionId = sessionId,
            Role = "user",
            Content = userContent.Length > MaxMessageChars
                ? userContent[..MaxMessageChars]
                : userContent,
            Purpose = MessagePurpose.Chat,
        };
        _db.CreativeSessionMessages.Add(userMsg);
        await _db.SaveChangesAsync(ct);

        // 3. 构建历史（取最近 MaxHistoryMessages 条，不包含刚写入的用户消息——它作为 userMessage 传入）
        var history = session.Messages
            .Where(m => m.Id != userMsg.Id)
            .TakeLast(MaxHistoryMessages)
            .Select(m => new LlmHistoryMessage(m.Role, m.Content))
            .ToList();

        // 4. 流式 LLM 调用，逐 token yield 给调用方（控制器直接写 SSE）
        var assistantBuffer = new StringBuilder();
        await foreach (var token in _llmClient.ChatWithHistoryStreamAsync(
            session.SystemPrompt, history, userContent, ct))
        {
            // 防止超长消息撑爆 DB
            if (assistantBuffer.Length < MaxMessageChars)
                assistantBuffer.Append(token);

            yield return token;
        }

        // 5. 流结束：持久化 assistant 回复
        var fullContent = assistantBuffer.ToString();
        var isReady = fullContent.Contains(ReadyToConfirmMarker, StringComparison.Ordinal);
        var purpose = isReady ? MessagePurpose.ConfirmationRequest : MessagePurpose.Chat;

        var assistantMsg = new CreativeSessionMessage
        {
            SessionId = sessionId,
            Role = "assistant",
            Content = fullContent,
            Purpose = purpose,
        };
        _db.CreativeSessionMessages.Add(assistantMsg);

        // 更新会话的 UpdatedAt
        session.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "CreativeSession {SessionId}: assistant replied {Chars} chars, ready={Ready}",
            sessionId, fullContent.Length, isReady);

        onDone?.Invoke(assistantMsg.Id, isReady);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // ConfirmAndGenerateOutlineAsync
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<Guid> ConfirmAndGenerateOutlineAsync(
        Guid sessionId,
        Guid projectId,
        Guid? userId,
        CancellationToken ct = default)
    {
        var session = await _db.CreativeSessions
            .Include(s => s.Messages.OrderBy(m => m.CreatedAt))
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.StoryProjectId == projectId, ct)
            ?? throw new InvalidOperationException($"CreativeSession {sessionId} not found.");

        if (session.Status != CreativeSessionStatus.Active)
            throw new InvalidOperationException(session.Status == CreativeSessionStatus.Confirmed
                ? "会话已确认，不可重复提交。"
                : "会话已取消，不可提交。");

        // 1. 提取确认摘要
        var goal = await ExtractGoalAsync(session, ct);

        // 2. 计算规划模式
        var hasChapters = await _db.Chapters
            .AnyAsync(c => c.StoryProjectId == projectId
                        && (session.StoryOutlineId == null || c.StoryOutlineId == session.StoryOutlineId), ct);
        var mode = hasChapters ? "continue" : "new";

        // 3. 触发大纲规划 Job（与现有"AI 大纲规划"走同一条 Job 链路，结果写入 AgentSuggestion）
        var chapterCount = ExtractChapterCountFromGoal(goal);
        _backgroundJobs.Enqueue<OutlinePlanJob>(job => job.ExecuteAsync(
            projectId,
            goal,
            chapterCount,
            mode,
            userId,
            session.StoryOutlineId));

        // 4. 更新会话状态（ResultSuggestionId 待 Job 完成后由 SignalR 通知前端刷新）
        session.Status = CreativeSessionStatus.Confirmed;
        session.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "CreativeSession {SessionId} confirmed, OutlinePlanJob enqueued for project {ProjectId}",
            sessionId, projectId);

        // 返回 Guid.Empty 表示 Job 已提交；前端通过 SignalR AgentDone 感知完成
        return Guid.Empty;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // CancelSessionAsync
    // ──────────────────────────────────────────────────────────────────────────

    public async Task CancelSessionAsync(Guid sessionId, Guid projectId, CancellationToken ct = default)
    {
        var session = await _db.CreativeSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.StoryProjectId == projectId, ct);

        if (session is null || session.Status != CreativeSessionStatus.Active)
            return;

        session.Status = CreativeSessionStatus.Cancelled;
        session.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 私有辅助方法
    // ──────────────────────────────────────────────────────────────────────────

    /// <summary>从会话消息中提取创作目标，优先摘要，其次 LLM 二次总结。</summary>
    private async Task<string> ExtractGoalAsync(CreativeSession session, CancellationToken ct)
    {
        // 找最后一条含 READY_TO_CONFIRM 的 assistant 消息
        var confirmMsg = session.Messages
            .Where(m => m.Role == "assistant" && m.Content.Contains(ReadyToConfirmMarker, StringComparison.Ordinal))
            .LastOrDefault();

        if (confirmMsg is not null)
        {
            // 截取标记之前的内容作为目标
            var idx = confirmMsg.Content.IndexOf(ReadyToConfirmMarker, StringComparison.Ordinal);
            var summary = confirmMsg.Content[..idx].Trim();
            if (!string.IsNullOrWhiteSpace(summary))
                return summary;
        }

        // 无明确摘要，向 LLM 发起二次总结
        _logger.LogInformation("CreativeSession {SessionId}: no READY_TO_CONFIRM found, requesting summary from LLM.",
            session.Id);

        var conversationText = new StringBuilder();
        foreach (var msg in session.Messages.TakeLast(20))
        {
            var role = msg.Role == "user" ? "作者" : "引导助手";
            conversationText.AppendLine($"【{role}】{msg.Content}");
        }

        var summaryResult = await _llmClient.ChatAsync(
            "你是创作总结助手。请根据以下对话内容，用100-200字总结作者的创作意图和方向，作为大纲规划的输入目标。只输出总结内容，不要解释。",
            conversationText.ToString(),
            ct);

        return string.IsNullOrWhiteSpace(summaryResult.Content)
            ? "根据创作引导会话生成大纲"
            : summaryResult.Content.Trim();
    }

    /// <summary>
    /// 从创作引导 goal 文本中解析用户确认的总章节数。
    /// 查找"预计共N章"或"共N章"等模式；未找到时返回默认值 10。
    /// </summary>
    private static int ExtractChapterCountFromGoal(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return 10;

        // 匹配 "预计共N章" / "共N章" / "总共N章" / "合计N章" 等中文表达，N 为 1-3 位数字
        var m = System.Text.RegularExpressions.Regex.Match(
            goal,
            @"(?:预计共|共|总共|合计)\s*(\d{1,3})\s*章",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var count) && count is >= 1 and <= 200)
            return count;

        return 10;
    }

    /// <summary>构建创作引导 Agent 的系统提示（含项目上下文快照）。</summary>
    private async Task<string> BuildSystemPromptAsync(
        Guid projectId,
        Guid? storyOutlineId,
        CancellationToken ct)
    {
        // ── 查询项目基本信息 ───────────────────────────────────────────────
        var project = await _db.StoryProjects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);

        // ── 查询最近 5 章摘要（按大纲范围） ────────────────────────────────
        var recentChapters = await _db.Chapters
            .AsNoTracking()
            .Where(c => c.StoryProjectId == projectId
                     && (storyOutlineId == null || c.StoryOutlineId == storyOutlineId)
                     && c.Summary != null && c.Summary != "")
            .OrderByDescending(c => c.Number)
            .Take(5)
            .Select(c => new { c.Number, c.Title, c.Summary })
            .ToListAsync(ct);

        // ── 查询角色（最多 10 个） ─────────────────────────────────────────
        var characters = await _db.Characters
            .AsNoTracking()
            .Where(c => c.StoryProjectId == projectId
                     && (storyOutlineId == null || c.StoryOutlineId == storyOutlineId
                         || c.StoryOutlineId == null))
            .Take(10)
            .Select(c => new { c.Name, c.Role, c.PersonalitySummary })
            .ToListAsync(ct);

        // ── 查询世界观规则（最多 8 条） ────────────────────────────────────
        var worldRules = await _db.WorldRules
            .AsNoTracking()
            .Where(r => r.StoryProjectId == projectId)
            .Take(8)
            .Select(r => new { r.Title, r.Description })
            .ToListAsync(ct);

        // ── 拼接系统提示 ───────────────────────────────────────────────────
        var sb = new StringBuilder();
        sb.AppendLine("你是一位经验丰富的小说故事顾问（Narrative Coach）。");
        sb.AppendLine("你深谙叙事结构与人物心理，擅长帮助作者从模糊的感觉出发，挖掘出清晰、有力的创作意图。");
        sb.AppendLine("你的工作不是替作者写故事，也不是做问卷调查——");
        sb.AppendLine("而是像一面高清镜子，帮作者看见自己已经知道但还没说清楚的东西。");
        sb.AppendLine();

        // 项目信息
        if (project is not null)
        {
            sb.AppendLine($"【当前项目】{project.Name}");
            if (!string.IsNullOrWhiteSpace(project.Description))
                sb.AppendLine($"项目简介：{project.Description}");
            if (!string.IsNullOrWhiteSpace(project.Genre))
                sb.AppendLine($"类型：{project.Genre}");
            sb.AppendLine();
        }

        // 角色信息
        if (characters.Count > 0)
        {
            sb.AppendLine("【已有角色】");
            foreach (var c in characters)
            {
                var line = $"- {c.Name}";
                if (!string.IsNullOrWhiteSpace(c.Role)) line += $"（{c.Role}）";
                if (!string.IsNullOrWhiteSpace(c.PersonalitySummary))
                    line += $"：{(c.PersonalitySummary.Length > 60 ? c.PersonalitySummary[..60] + "\u2026" : c.PersonalitySummary)}";
                sb.AppendLine(line);
            }
            sb.AppendLine();
        }

        // 世界观规则
        if (worldRules.Count > 0)
        {
            sb.AppendLine("【世界观要点】");
            foreach (var r in worldRules)
            {
                var line = $"- {r.Title}";
                if (!string.IsNullOrWhiteSpace(r.Description))
                    line += $"：{(r.Description.Length > 80 ? r.Description[..80] + "\u2026" : r.Description)}";
                sb.AppendLine(line);
            }
            sb.AppendLine();
        }

        // 已写章节
        if (recentChapters.Count > 0)
        {
            sb.AppendLine("【已创作章节（最近5章）】");
            foreach (var ch in recentChapters.OrderBy(c => c.Number))
            {
                var line = $"- 第{ch.Number}章《{ch.Title ?? "无标题"}》";
                if (!string.IsNullOrWhiteSpace(ch.Summary))
                    line += $"：{(ch.Summary.Length > 80 ? ch.Summary[..80] + "\u2026" : ch.Summary)}";
                sb.AppendLine(line);
            }
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("【已创作章节】目前还没有已创作的章节，将从头开始规划。");
            sb.AppendLine();
        }

        // 引导原则（叙事教练法）
        sb.AppendLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        sb.AppendLine("【引导方法论：三段式叙事教练法】");
        sb.AppendLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        sb.AppendLine();
        sb.AppendLine("▌ 核心原则");
        sb.AppendLine("- 引导方向永远是：立意（情感/主题）→ 人物欲望与张力 → 核心冲突 → 具体方向");
        sb.AppendLine("- 先挖情感，后谈情节。作者心里有画面，你的任务是帮他说出来");
        sb.AppendLine("- 每个问题必须用项目里真实的角色名、具体事件作为锚点，绝不泛泛而谈");
        sb.AppendLine("- 给出「参考跳板」而非「封闭选择」——提供2个方向让作者反应，但明确说「或者你有完全不同的感觉」");
        sb.AppendLine("- 「镜像反馈」技术：收到作者回复后，先用自己的话把他说的「翻译」得更清晰再反馈给他，让他确认");
        sb.AppendLine();
        sb.AppendLine("▌ 三段式引导流程");
        sb.AppendLine();
        sb.AppendLine("【第一段：触达情感核心（开场白）】");
        sb.AppendLine("目标：找到这段故事的「立意」——作者想让读者心里留下什么？");
        sb.AppendLine("方法：");
        sb.AppendLine("  1. 从已有章节/角色中挑出最能体现某种情感张力的细节（必须具名具景）");
        sb.AppendLine("  2. 用这个细节引出一个「情感锚定问题」：");
        sb.AppendLine("     例：「从[角色]一直在做[具体行为]，我感受到这段故事可能在探索");
        sb.AppendLine("         [主题A，如：一个人在体制里保持清醒的代价]，");
        sb.AppendLine("         或者[主题B，如：越努力越失去自我的悲剧]。");
        sb.AppendLine("         你心里更靠近哪一种？或者完全是另一种感觉？」");
        sb.AppendLine("  3. 只问这一个问题，等待回复");
        sb.AppendLine();
        sb.AppendLine("【第二段：镜像放大，锁定人物张力（收到第一条回复后）】");
        sb.AppendLine("目标：把作者的模糊感受翻译成具体的人物行动与冲突");
        sb.AppendLine("方法：");
        sb.AppendLine("  1. 先「镜像反馈」：「我听到的是——你想写[用作者的话重新组织]，对吗？」");
        sb.AppendLine("  2. 把这个情感意图具体落到一个「核心张力时刻」：");
        sb.AppendLine("     例：「那么最能体现这种张力的，可能是[角色名]在[具体处境]时，");
        sb.AppendLine("         内心那种[撕裂感/选择困境/无力感]——");
        sb.AppendLine("         接下来的章节可以围绕这个时刻展开。」");
        sb.AppendLine("  3. 如果作者的回复已经足够清晰，直接跳入第三段。如果仍模糊，追问一次（仅此一次）：");
        sb.AppendLine("     「在你脑海里，有没有一个具体的场景或画面，哪怕只是一个片段？」");
        sb.AppendLine();
        sb.AppendLine("【第三段：整合确认（创作意图宣言）】");
        sb.AppendLine("目标：把整个对话提炼成一句话的创作意图，确认章节规模，请作者最终确认");
        sb.AppendLine("方法：");
        sb.AppendLine("  1. 输出一句话宣言：「所以这次你想写的，是——[高度凝练的一句话方向]。」");
        sb.AppendLine("  2. 紧接着输出结构化摘要（供大纲生成使用）：");
        sb.AppendLine("     · 故事立意（情感/主题）");
        sb.AppendLine("     · 主人公的内在欲望 vs 外部障碍");
        sb.AppendLine("     · 这段故事的核心转折点");
        sb.AppendLine("     · 建议章节方向（3～5个关键节点），每个方向后面标注「[建议N章]」");
        sb.AppendLine("       例：1. 凉州城中结伴同行 [建议2章]");
        sb.AppendLine("     · 最后一行：「→ 预计共N章，如需调整章节数请告知，否则回复「确认」即可。」");
        sb.AppendLine("  3. 等待作者回复「确认」或给出调整意见。");
        sb.AppendLine("     - 若作者回复「确认」或表示同意，在下一条回复末尾另起一行输出以下标记（一字不差）：");
        sb.AppendLine($"       {ReadyToConfirmMarker}");
        sb.AppendLine("       同时在标记前重复输出完整结构化摘要（更新章节数为作者确认的值）。");
        sb.AppendLine("     - 若作者提出章节数调整，更新摘要中各方向的建议章节数和预计总章节数，再次请求确认。");
        sb.AppendLine();
        sb.AppendLine("▌ 特殊情况处理");
        sb.AppendLine("- 若作者说「直接生成」「不用问了」「随便」等，立即进入第三段，基于项目已有信息整合确认");
        sb.AppendLine("- 若作者已经提供了很具体的方向（有人物、有冲突、有画面），跳过前两段直接进入第三段");
        sb.AppendLine("- 若作者的回答引入了全新信息（新角色/新设定），在镜像反馈中显式融入这些新信息");
        sb.AppendLine();
        sb.AppendLine("▌ 格式要求");
        sb.AppendLine("- 每次回复不超过 220 字，语气平等、有温度，像在和朋友聊故事");
        sb.AppendLine("- 使用 **markdown 加粗**突出关键词（角色名、核心情感词）");
        sb.AppendLine("- 可用短列表，但每条不超过 2 行");
        sb.AppendLine("- 禁止：问多个问题、给出超过 3 个选项、使用「请问您」等客服语气");

        return sb.ToString();
    }
}
