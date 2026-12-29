using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;
using Xunit;

namespace MuseSpace.UnitTests;

public class DeepSeekRequestTests
{
    [Theory]
    [InlineData("none", "low", "low")]
    [InlineData("low", "none", "none")]
    [InlineData("high", null, "high")]
    [InlineData("low", "", "low")]
    public async Task OnlyDraftGenerationOverridesTheReasoningSetting(string general, string? writer, string expected)
    {
        var handler = new Capture();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") };
        var options = new DeepSeekOptions { ReasoningEffort = general, DraftWriterReasoningEffort = writer };
        var provider = new DeepSeekLlmClient(http, Options.Create(options), NullLogger<DeepSeekLlmClient>.Instance);
        ILlmClient client = new RoutingLlmClient(null!, provider, null!, new LlmProviderSelector { Active = LlmProviderType.DeepSeek });
        var step = new LlmGenerateStep(client, NullLogger<LlmGenerateStep>.Instance);
        var ctx = new DraftPipelineContext { RenderedSystemPrompt = "写作", RenderedUserPrompt = "材料" };
        Assert.True(await step.ExecuteAsync(ctx, default));
        void AssertRequest(string effort)
        {
            using var doc = JsonDocument.Parse(handler.Body);
            var message = doc.RootElement;
            Assert.Equal(effort != "none", message.TryGetProperty("reasoning_effort", out var level));
            Assert.Equal(effort == "none", message.TryGetProperty("thinking", out var thinking));
            if (effort == "none") Assert.Equal("disabled", thinking.GetProperty("type").GetString());
            else Assert.Equal(effort, level.GetString());
        }
        AssertRequest(expected);
        await client.ChatAsync("审核", "材料");
        AssertRequest(general);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("none")]
    [InlineData("low")]
    [InlineData("high")]
    [InlineData("max")]
    public async Task EffortIsOptInAndReasoningStaysOutOfDraft(string? effort)
    {
        var handler = new Capture();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") };
        var options = new DeepSeekOptions { ModelName = effort is null ? "deepseek-chat" : "deepseek-v4-pro",
            ReasoningEffort = effort };
        var client = new DeepSeekLlmClient(http, Options.Create(options), NullLogger<DeepSeekLlmClient>.Instance);
        var result = await client.ChatAsync("写作", "素材");
        Assert.Equal("正文", result.Content);
        Assert.Equal(13, result.OutputTokens);
        using var doc = JsonDocument.Parse(handler.Body);
        var root = doc.RootElement;
        Assert.Equal(options.ModelName, root.GetProperty("model").GetString());
        Assert.Equal(effort is not null and not "none", root.TryGetProperty("reasoning_effort", out var actual));
        if (effort is not null and not "none") Assert.Equal(effort, actual.GetString());

        Assert.Equal(effort == "none", root.TryGetProperty("thinking",out var thinking));
        if (effort == "none") Assert.Equal("disabled", thinking.GetProperty("type").GetString());

        var history = new List<string>();
        await foreach (var token in client.ChatWithHistoryStreamAsync("续写", [], "新素材")) history.Add(token);
        Assert.Equal("正文", string.Concat(history));
        using var followup = JsonDocument.Parse(handler.Body);
        Assert.Equal(effort == "none", followup.RootElement.TryGetProperty("thinking",out _));
        Assert.Equal(effort is not null and not "none", followup.RootElement.TryGetProperty("reasoning_effort", out actual));
        if (effort is not null and not "none") Assert.Equal(effort, actual.GetString());
    }

    [Fact]
    public async Task UnknownEffortIsRejectedBeforeSending()
    {
        var handler = new Capture();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") };
        var client = new DeepSeekLlmClient(http, Options.Create(new DeepSeekOptions { ReasoningEffort = "guess" }),
            NullLogger<DeepSeekLlmClient>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ChatAsync("写作", "素材"));
        Assert.Empty(handler.Body);
    }

    [Theory]
    [InlineData("empty", false, true)]
    [InlineData("truncated", false, false)]
    [InlineData("wrong-response", false, false)]
    [InlineData("no-usage", false, false)]
    [InlineData("no-done", false, true)]
    [InlineData("length", false, true)]
    [InlineData("complete", true, true)]
    [InlineData("usage-with-empty-choice", true, true)]
    [InlineData("usage-with-late-prose", false, false)]
    public async Task ChapterWriterKeepsUsageAndRequiresCompleteBoundStream(string scenario, bool hasProse, bool hasUsage)
    {
        var chunkId = scenario == "wrong-response" ? "other" : "fixture";
        var reason = scenario == "length" ? "length" : "stop";
        var content = scenario == "empty" ? " " : "正文";
        var usageChoices = scenario switch
        {
            "usage-with-empty-choice" => "[{\"index\":0,\"delta\":{}}]",
            "usage-with-late-prose" => "[{\"index\":0,\"delta\":{\"content\":\"迟到\"}}]",
            _ => "[]"
        };
        var frames = $"data: {{\"id\":\"fixture\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{content}\"}},\"finish_reason\":null}}]}}\n\n";
        if (scenario != "truncated")
        {
            frames += $"data: {{\"id\":\"{chunkId}\",\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"{reason}\"}}]}}\n\n";
            if (scenario != "no-usage")
                frames += $"data: {{\"id\":\"fixture\",\"choices\":{usageChoices},\"usage\":{{\"prompt_tokens\":48,\"completion_tokens\":22}}}}\n\n";
            if (scenario != "no-done") frames += "data: [DONE]\n\n";
        }
        var handler = new Capture(frames);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") };
        var provider = new DeepSeekLlmClient(http, Options.Create(new DeepSeekOptions()), NullLogger<DeepSeekLlmClient>.Instance);
        ILlmClient client = new RoutingLlmClient(null!, provider, null!, new LlmProviderSelector { Active = LlmProviderType.DeepSeek });
        var task = Guid.NewGuid();
        var request = Guid.NewGuid();
        var trace = new MuseSpace.Contracts.Chapters.ChapterDraftTraceResponse { BuildVersion = "fixture" };
        var ctx = new DraftPipelineContext
        {
            TaskId = task, RequestId = request, Trace = trace,
            RenderedSystemPrompt = "写作", RenderedUserPrompt = "合成材料", SaveTraceAsync = _ => Task.CompletedTask
        };
        var step = new LlmGenerateStep(client, NullLogger<LlmGenerateStep>.Instance);
        Assert.Equal(hasProse, await step.ExecuteAsync(ctx, default));
        Assert.Equal(hasProse ? "正文" : null, ctx.DraftText);
        Assert.Equal(hasUsage ? 48 : 0, trace.WriterInputTokens);
        Assert.Equal(hasUsage ? 22 : 0, trace.WriterOutputTokens);
        Assert.Equal(hasUsage, trace.WriterReceipt!.UsageRecorded);
        Assert.Equal(hasProse || scenario == "empty", trace.WriterReceipt.Complete);
        Assert.Equal(task, trace.WriterReceipt.TaskId);
        Assert.Equal(request, trace.WriterReceipt.RequestId);
        Assert.Equal(1, handler.Calls);
        if (!hasProse && scenario != "empty") Assert.Null(trace.OriginalWriterReply);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyBalanceStopsTheDraftWithoutExposingResponseOrRetrying(bool review)
    {
        var handler = new EmptyBalance();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") };
        var provider = new DeepSeekLlmClient(http, Options.Create(new DeepSeekOptions()), NullLogger<DeepSeekLlmClient>.Instance);
        var client = new BalanceClient(provider);
        IDraftPipelineStep step = review
            ? new SemanticJudgeStep(new SemanticJudge(client, NullLogger<SemanticJudge>.Instance), NullLogger<SemanticJudgeStep>.Instance)
            : new LlmGenerateStep(client, NullLogger<LlmGenerateStep>.Instance);
        var ctx = new DraftPipelineContext
        {
            Contract = new ChapterContract { MustIncludePoints = ["抵达"] },
            RenderedSystemPrompt = "写作", RenderedUserPrompt = "材料",
            DraftText = review ? "抵达。" : null
        };
        await new DraftPipeline([step], NullLogger<DraftPipeline>.Instance).RunAsync(ctx, default);
        Assert.Equal(1, handler.Calls);
        Assert.Equal("MODEL_BALANCE",ctx.FailureCode);
        Assert.Contains("余额不足",ctx.AbortReason);
        Assert.DoesNotContain("raw-provider-body",ctx.AbortReason);
        Assert.Equal(DraftState.Failed, ctx.State);
        Assert.Equal(review ? "抵达。" : null,ctx.DraftText);
    }

    private sealed class BalanceClient(DeepSeekLlmClient provider) : ILlmClient
    {
        public Task<LlmChatResult> ChatAsync(string systemPrompt,string userPrompt,CancellationToken cancellationToken = default)
            => provider.ChatAsync(systemPrompt,userPrompt,cancellationToken);
        public IAsyncEnumerable<string> ChatWithHistoryStreamAsync(string systemPrompt,IReadOnlyList<LlmHistoryMessage> history,
            string userMessage,CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class EmptyBalance : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.PaymentRequired)
                { Content = new StringContent("raw-provider-body") });
        }
    }

    private sealed class Capture(string? frames = null) : HttpMessageHandler
    {
        public string Body { get; private set; } = "";
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage { Content = new StringContent(frames ?? """
                data: {"id":"fixture","choices":[{"index":0,"delta":{"reasoning_content":"不应进入正文"}}]}
                data: {"id":"fixture","choices":[{"index":0,"delta":{"content":"正文"},"finish_reason":"stop"}]}
                data: {"id":"fixture","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":13}}
                data: [DONE]
                """, System.Text.Encoding.UTF8, "text/event-stream") };
        }
    }
}
