using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

/// <summary>否定约束必中要点：无正面引文时以 absence+核查范围通过证据门，
/// 被禁内容出现时拦截，缺核查范围声明不放行。</summary>
public sealed class NegativeMustIncludePointTests
{
    private sealed class FixedClient(string reply) : ILlmClient
    {
        public Task<LlmChatResult> ChatAsync(string systemPrompt, string userPrompt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LlmChatResult { Content = reply });

        public IAsyncEnumerable<string> ChatWithHistoryStreamAsync(
            string systemPrompt, IReadOnlyList<LlmHistoryMessage> history, string userMessage,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static ChapterContract Contract() => new()
    {
        ChapterNumber = 1,
        SceneGoal = "入村",
        MustIncludePoints = ["【否定约束】本章无借执念，不泄露抚恤冒领真相"],
    };

    private static string Verdict(string check) => $$"""
        {"scores":{"goal_adherence":0.9,"character_fidelity":0.9,"temporal_boundary":0.9,"continuity":0.9,"reveal_compliance":0.9},
         "must_include_checks":[{{check}}]}
        """;

    [Fact]
    public async Task AbsenceWithScopeDeclarationPassesEvidenceGate()
    {
        var judge = new SemanticJudge(new FixedClient(Verdict(
            """{"index":1,"basis":"absence","evidence":[],"reason":"已通读全文核查，未出现借执念与抚恤冒领","finding":"supported"}""")),
            NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(Contract(), "沈默走进祠堂，老妇人问他船到了没有。", default);
        Assert.True(verdict.Passed);
        Assert.True(verdict.MustIncludeChecks[0].Met);
        Assert.True(verdict.MustIncludeChecks[0].EvidenceFound);
    }

    [Fact]
    public async Task ForbiddenContentIsBlockedWithQuote()
    {
        var judge = new SemanticJudge(new FixedClient(Verdict(
            """{"index":1,"basis":"absence","evidence":["他握住木牌借执念脱身"],"reason":"正文出现了借执念","finding":"contradicted"}""")),
            NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(Contract(), "他握住木牌借执念脱身，喘着气跑开。", default);
        Assert.False(verdict.Passed);
        Assert.False(verdict.MustIncludeChecks[0].Met);
    }

    [Fact]
    public async Task AbsenceWithoutScopeDeclarationIsNotReleased()
    {
        // 复核轮同样缺声明时不得放行（两次调用返回同一结论）。
        var judge = new SemanticJudge(new FixedClient(Verdict(
            """{"index":1,"basis":"absence","evidence":[],"reason":"没看到","finding":"supported"}""")),
            NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(Contract(), "沈默走进祠堂。", default);
        Assert.False(verdict.Passed);
    }

    [Fact]
    public void WriterInstructionStripsNegativeMarker()
    {
        var text = AuthorRequirement.ForWriter("【否定约束】本章无借执念");
        Assert.Contains("禁止出现", text);
        Assert.Contains("本章无借执念", text);
        Assert.DoesNotContain("【否定约束】", text);
    }
}
