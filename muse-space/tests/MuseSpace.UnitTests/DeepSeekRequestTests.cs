using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Infrastructure.Llm;
using Xunit;

namespace MuseSpace.UnitTests;

public class DeepSeekRequestTests
{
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

    private sealed class Capture : HttpMessageHandler
    {
        public string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage { Content = new StringContent("""
                data: {"choices":[{"delta":{"reasoning_content":"不应进入正文"}}]}
                data: {"choices":[{"delta":{"content":"正文"}}]}
                data: {"usage":{"completion_tokens":13}}
                data: [DONE]
                """) };
        }
    }
}
