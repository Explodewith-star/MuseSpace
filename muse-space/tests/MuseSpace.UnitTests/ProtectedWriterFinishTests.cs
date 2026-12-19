using System.Net;
using System.Security.Cryptography;
using System.Text;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Llm.Models;
using Xunit;

namespace MuseSpace.UnitTests;

public sealed class ProtectedWriterFinishTests
{
    private const string Usage = """{"prompt_tokens":12,"completion_tokens":10,"total_tokens":22}""";
    private const string Body = """{"choices":[{"index":0,"delta":{"content":"测试正文。"},"finish_reason":null}]}""";
    private const string Stop = """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""";
    private const string Counts = """{"choices":[],"usage":""" + Usage + "}";
    private const string Done = "[DONE]";
    private static string Stream(params string[] frames) =>
        string.Concat(frames.Select(frame => $"data: {frame}\n\n"));
    private static string WithUsage(string frame) => frame[..^1] + ",\"usage\":" + Usage + "}";
    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyStopReleasesTheExactSettledText(bool combined)
    {
        var last = Stop.Replace("{}", """{"content":"尾"}""");
        var run = new Run(combined ? Stream(Body, WithUsage(last), Done) : Stream(Body, last, Counts, Done));
        var result = await run.Send();
        Assert.Equal("测试正文。尾", result.Content);
        Assert.True(result.Evidence is { Finish: WriterFinish.Stop, Done: true, Settled: true });
        Assert.Equal(result.Evidence.Receipt, run.Settled);
        Assert.Equal(new ProtectedBlankSendReceipt(12, 10, Hash(result.Content)), run.Settled);
        Assert.Equal(0, run.Uncertain);
        await run.AssertFenced();
    }

    public static TheoryData<string> HeldFrames => new()
    {
        Stream(Body, WithUsage(Stop.Replace("stop", "length")), Done),
        Stream(Body, Stop.Replace("stop", "length"), Counts, Done),
        Stream(Body, Counts, Done),
        Stream(Body, Stop.Replace("\"stop\"", "null"), Counts, Done),
        Stream(Body, Stop.Replace("\"stop\"", "42"), Counts, Done),
        Stream(Body, Stop.Replace("stop", "STOP"), Counts, Done),
        Stream(Body, Stop.Replace("finish_reason", "FINISH_REASON"), Stop, Counts, Done),
        Stream(Body, Stop, """{"finish_reason":"length","usage":""" + Usage + "}", Done),
        Stream(Body, Stop.Replace("stop", "content_filter"), Counts, Done),
        Stream(Body, Stop.Replace("stop", "tool_calls"), Counts, Done),
        Stream(Body, Stop.Replace("stop", ""), Counts, Done),
        Stream(Body, Stop.Replace(":0", ":1"), Counts, Done),
        Stream(Body, Stop.Replace("\"stop\"", "\"length\",\"finish_reason\":\"stop\""), Counts, Done),
        Stream(Body, Stop.Replace("\"stop\"", "\"stop\",\"FINISH_REASON\":\"length\""), Counts, Done),
        Stream(Body, Stop.Replace("}]", "},{\"index\":1}]"), Counts, Done),
        Stream(Body, Stop, Stop, Counts, Done),
        Stream(Body, Stop, Stop.Replace("stop", "length"), Counts, Done),
        Stream(Body, Stop.Replace("stop", "length"), Stop, Counts, Done),
        Stream(Body, Stop, Body, Counts, Done),
        Stream(Body, Counts, Stop, Done),
        Stream(Stop, Counts, Done),
    };

    [Theory, MemberData(nameof(HeldFrames))]
    public async Task IncompleteTextCanBeChargedButNeverReleased(string frames)
    {
        var run = new Run(frames);
        var error = await Assert.ThrowsAsync<ProtectedBlankPhysicalHoldException>(run.Send);
        Assert.True(error.Evidence is { Settled: true, Done: true });
        Assert.Equal(run.Settled, error.Evidence.Receipt);
        Assert.Equal((12, 10), (run.Settled!.InputTokens, run.Settled.OutputTokens));
        Assert.DoesNotContain("测试正文", error.ToString());
        Assert.Equal(0, run.Uncertain);
        await run.AssertFenced();
    }

    [Fact]
    public async Task AZeroCompletionCountIsRetainedButCannotValidateNonemptyText()
    {
        var run = new Run(Stream(Body, Stop, Counts.Replace("10", "0").Replace("22", "12"), Done));
        await Assert.ThrowsAsync<ProtectedBlankPhysicalHoldException>(run.Send);
        Assert.Equal(new ProtectedBlankSendReceipt(12, 0, Hash("测试正文。")), run.Settled);
        await run.AssertFenced();
    }

    public static TheoryData<string> UncertainFrames => new()
    {
        Stream(Body, Stop, Done),
        Stream(Body, Stop, Counts, Done, Done),
        Stream(Body, Stop, Counts, Done, Body),
        Stream(Body, Stop, Counts, Counts.Replace("12", "13").Replace("22", "23"), Done),
        Stream(Body, Stop, Counts.Replace("22", "23"), Done),
        Stream(Body, Stop, Counts.Replace("12", "-1"), Done),
        Stream(Body, Stop, Counts.Replace("10", "101").Replace("22", "113"), Done),
        Stream(Body, Stop, Counts.Replace("12", "12,\"prompt_tokens\":12"), Done),
        Stream(Body, Stop, "{}", "bad JSON", Counts, Done),
        Stream(Body, Stop, """{"error":"provider error"}""", Counts, Done),
    };

    [Theory, MemberData(nameof(UncertainFrames))]
    public async Task UnverifiedReceiptsStayOccupied(string frames)
    {
        var run = new Run(frames);
        await Assert.ThrowsAsync<ProtectedBlankPhysicalHoldException>(run.Send);
        Assert.Null(run.Settled);
        Assert.Equal(1, run.Uncertain);
        await run.AssertFenced();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingDoneOrMissingMeterAckRetainsObservedCountsWithoutClaimingSettlement(bool done)
    {
        var run = new Run(Stream(Body, Stop, Counts) + (done ? Stream(Done) : "")) { RefuseSettlement = true };
        var error = await Assert.ThrowsAsync<ProtectedBlankPhysicalHoldException>(run.Send);
        Assert.True(error.Evidence is { Settled: false, Finish: WriterFinish.Stop });
        Assert.Equal(done, error.Evidence.Done);
        Assert.Equal(new ProtectedBlankSendReceipt(12, 10, Hash("测试正文。")), error.Evidence.Receipt);
        Assert.Equal(done ? 1 : 0, run.CompleteCalls);
        Assert.Equal(1, run.Uncertain);
        await run.AssertFenced();
    }

    [Fact]
    public async Task OrdinaryReaderStillReturnsLegacyContent()
    {
        using var response = Reply(Stream(Body, Stop.Replace("stop", "length"), Counts));
        Assert.Equal("测试正文。", (await SseStreamReader.ReadAsync(response, default)).Content);
    }

    private static HttpResponseMessage Reply(string data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(data, Encoding.UTF8, "text/event-stream")
    };

    private sealed class Run(string frames) : IProtectedBlankPhysicalLedger
    {
        private readonly ProtectedBlankScope scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), new string('a', 64));
        private ProtectedBlankAttempt? attempt;
        public int Sends, Uncertain, CompleteCalls;
        public bool RefuseSettlement { get; init; }
        public ProtectedBlankSendReceipt? Settled { get; private set; }

        public Task<ProtectedBlankResponse> Send() =>
            new ProtectedBlankDeepSeekOnce(this, new Uri("https://fixture.invalid/chat/completions"), "fake",
                "synthetic-only", TimeProvider.System, () => new Handler(this, frames))
                .SendOnceAsync(scope, "writer", new ChatCompletionRequest { Model = "fake", MaxTokens = 100 }, default);

        public async Task AssertFenced()
        {
            Assert.Equal(1, Sends);
            await Assert.ThrowsAsync<ProtectedBlankPhysicalHoldException>(Send);
            Assert.Equal(1, Sends);
            Assert.Equal(1, Uncertain + (Settled is null ? 0 : 1));
        }

        public Task<ProtectedBlankAttempt?> BeginAsync(ProtectedBlankAttemptBind exact, CancellationToken ct)
        {
            if (attempt is not null) return Task.FromResult<ProtectedBlankAttempt?>(null);
            attempt = new(Guid.NewGuid(), exact, DateTimeOffset.UtcNow.AddMinutes(1));
            return Task.FromResult<ProtectedBlankAttempt?>(attempt);
        }

        public Task<bool> CompleteAsync(ProtectedBlankAttempt exact, ProtectedBlankSendReceipt receipt, CancellationToken ct)
        {
            Assert.Equal(attempt, exact);
            CompleteCalls++;
            if (!RefuseSettlement) Settled = receipt;
            return Task.FromResult(!RefuseSettlement);
        }

        public Task MarkUncertainAsync(ProtectedBlankAttempt exact, CancellationToken ct)
        {
            Assert.Equal(attempt, exact);
            Uncertain++;
            return Task.CompletedTask;
        }

        private sealed class Handler(Run run, string data) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                run.Sends++;
                return Task.FromResult(Reply(data));
            }
        }
    }
}
