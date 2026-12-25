using System.Text.Json;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Llm;
using Xunit;

namespace MuseSpace.UnitTests;

public sealed class ChapterDraftRecoveryTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void OwnerParentAndVersionAreBoundToApprovedCurrentInstruction()
    {
        var owner = Guid.NewGuid();
        var chapter = Guid.NewGuid();
        var scope = new LocalDotPhases.Scope(owner, Guid.NewGuid(), Guid.NewGuid(), chapter, 2, 88,
            DateTimeOffset.UtcNow.AddMinutes(30), "/synthetic");
        var approval = new LocalDotPhases.RecoveryApproval(chapter, "本章才看到新证物");
        var request = new ChapterDraftRecoveryRequest(Guid.NewGuid(), chapter, 88, " 本章才看到新证物 ");
        Assert.True(ChapterDraftRecovery.RequestMatches(scope, approval, owner, request));
        Assert.False(ChapterDraftRecovery.RequestMatches(scope, approval, Guid.NewGuid(), request));
        Assert.False(ChapterDraftRecovery.RequestMatches(scope with {Number=3}, approval, owner, request));
        Assert.False(ChapterDraftRecovery.RequestMatches(scope, approval, owner, request with {RequestId=Guid.Empty}));
        Assert.False(ChapterDraftRecovery.RequestMatches(scope, approval, owner, request with {ExpectedChapterVersion=89}));
        Assert.False(ChapterDraftRecovery.RequestMatches(scope, approval, owner, request with {ExpectedFailedTaskId=Guid.NewGuid()}));
        Assert.False(ChapterDraftRecovery.RequestMatches(scope, approval, owner, request with {Instruction="加入未发生旧事"}));
    }

    [Fact]
    public void RecoveryRequestDoesNotAcceptDraftOrProviderFields()
    {
        var literal = $$"""
            {"requestId":"{{Guid.NewGuid()}}","expectedFailedTaskId":"{{Guid.NewGuid()}}","expectedChapterVersion":88,
            "instruction":"本章才看到新证物","draftText":"旁路文本"}
            """;
        Assert.Throws<JsonException>(()=>JsonSerializer.Deserialize<ChapterDraftRecoveryRequest>(literal,Web));
    }

    [Fact]
    public void ExistingOrdinaryTraceDoesNotGainNullableRecoveryProperty()
    {
        var ordinary = new ChapterDraftTraceResponse{ BuildVersion="synthetic", ChapterVersion=8 };
        var raw = JsonSerializer.Serialize(ordinary,Web);
        Assert.DoesNotContain("recoveryAttempt",raw);
        Assert.Null(JsonSerializer.Deserialize<ChapterDraftTraceResponse>(raw,Web)!.RecoveryAttempt);
    }
}
