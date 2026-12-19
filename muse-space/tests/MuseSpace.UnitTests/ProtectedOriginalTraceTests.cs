using System.Text.Json;
using System.Text.Json.Nodes;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting;
using Xunit;

namespace MuseSpace.UnitTests;

public sealed class ProtectedOriginalTraceTests
{
    private const string Body = "  合成正文。\n";
    private static string Valid() => JsonSerializer.Serialize(new ChapterDraftTraceResponse
    {
        BuildVersion = "fixture",
        ChapterVersion = 42,
        WriterRequested = true,
        WriterResponded = true,
        WriterInputTokens = 12,
        WriterOutputTokens = 10,
        OriginalDraft = Body,
        OriginalWriter = new("stop", true, true, ChapterStoryText.Fingerprint(Body).ToLowerInvariant()),
        Steps = [new(ApprovedBlankOriginalDraft.TrialMarker, "Completed", null)],
    }, JsonSerializerOptions.Web);

    [Fact]
    public void ReadRequiresExactBodyAndCurrentVersion()
    {
        var payload = Valid();
        Assert.Equal(Body, ChapterDraftTracker.VerifyOriginalTrace(payload, 42)?.OriginalDraft);
        Assert.Null(ChapterDraftTracker.VerifyOriginalTrace(payload, 43));
    }

    [Theory]
    [InlineData("originalWriter", null)]
    [InlineData("originalWriter.finish", null)]
    [InlineData("originalWriter.finish", "\"length\"")]
    [InlineData("originalWriter.done", "false")]
    [InlineData("originalWriter.settled", "false")]
    [InlineData("originalWriter.responseSha256", null)]
    [InlineData("originalWriter.responseSha256", "\"bad\"")]
    [InlineData("originalDraft", "\"合成正文。\"")]
    [InlineData("originalDraft", null)]
    [InlineData("chapterVersion", null)]
    [InlineData("writerRequested", "false")]
    [InlineData("writerResponded", "false")]
    [InlineData("writerInputTokens", "0")]
    [InlineData("writerOutputTokens", "0")]
    [InlineData("writerOutputTokens", "20001")]
    [InlineData("writerOutputTokens", "\"10\"")]
    [InlineData("steps", "[]")]
    [InlineData("steps", "[{\"step\":\"OriginalDraftOnlyV1\",\"status\":\"Held\"}]")]
    public void WithholdsTextOnIncompleteOrInconsistentEvidence(string field, string? replacement)
    {
        var document = JsonNode.Parse(Valid())!.AsObject();
        var keys = field.Split('.');
        var target = keys.Length == 1 ? document : document[keys[0]]!.AsObject();
        if (replacement is null) Assert.True(target.Remove(keys[^1]));
        else target[keys[^1]] = JsonNode.Parse(replacement);
        Assert.Null(ChapterDraftTracker.VerifyOriginalTrace(document.ToJsonString(), 42));
    }

    [Fact]
    public void MalformedOrAmbiguousSnapshotsCannotReleaseText()
    {
        var payload = Valid();
        Assert.Null(ChapterDraftTracker.VerifyOriginalTrace(payload[..^1], 42));
        foreach (var key in new[] { "settled", "Settled" })
        {
            var mixed = payload.Replace("\"settled\":true", $"\"{key}\":false,\"settled\":true");
            Assert.NotEqual(payload, mixed);
            Assert.Null(ChapterDraftTracker.VerifyOriginalTrace(mixed, 42));
        }
    }
}
