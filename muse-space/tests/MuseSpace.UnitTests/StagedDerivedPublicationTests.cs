using System.Security.Cryptography;
using System.Text.Json;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Jobs;
using Xunit;

namespace MuseSpace.UnitTests;

public sealed class StagedDerivedPublicationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DraftOrigin Origin = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1,
        ChapterStoryText.Fingerprint("The synthetic lighthouse keeper opened the door."));
    private const uint Ready = 17;
    private const uint Selected = 18;

    private static ChapterDraftTraceResponse Build()
    {
        var payload = JsonSerializer.SerializeToElement(Array.Empty<object>(), Json);
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload, Json)));
        return new ChapterDraftTraceResponse
        {
            BuildVersion = "synthetic",
            SavedTextHash = Origin.Hash,
            Contract = JsonSerializer.SerializeToElement(new
            {
                projectId = Origin.ProjectId, chapterId = Origin.ChapterId, outlineId = Origin.OutlineId,
                chapterNumber = Origin.Number
            }),
            StagedDerived = new[] {"events", "facts", "threads"}.Select(step => new StagedDerivedOutput(step, Owner,
                Origin.ProjectId, Origin.OutlineId, Origin.ChapterId, Origin.Number, Origin.TaskId,
                Ready, Origin.Hash, hash, payload)).ToList()
        };
    }

    [Fact]
    public void CompleteAllowsExactlyThreeExplicitEmptySets() =>
        Assert.True(StagedDerivedPublication.IsComplete(Build(), Origin, Owner, Ready));

    [Fact]
    public void MissingDuplicateForeignStaleAndDriftedArtifactsFailClosed()
    {
        var trace = Build();
        trace.StagedDerived.RemoveAt(0);
        Assert.False(StagedDerivedPublication.IsComplete(trace, Origin, Owner, Ready));
        trace = Build();
        trace.StagedDerived[1] = trace.StagedDerived[0];
        Assert.False(StagedDerivedPublication.IsComplete(trace, Origin, Owner, Ready));
        trace = Build();
        Assert.False(StagedDerivedPublication.IsComplete(trace, Origin, Guid.NewGuid(), Ready));
        Assert.False(StagedDerivedPublication.IsComplete(trace, Origin, Owner, Selected));
        trace.StagedDerived[0] = trace.StagedDerived[0] with { Payload = JsonSerializer.SerializeToElement(new[] { "changed" }) };
        Assert.False(StagedDerivedPublication.IsComplete(trace, Origin, Owner, Ready));
    }

    [Fact]
    public void ProvenanceRequiresActualVersionAndSealsAndNeverReAdopts()
    {
        var trace = Build();
        Assert.False(StagedDerivedPublication.MatchesSelection(trace, Origin, Owner, Selected));
        trace.DerivedPublication = new(Guid.NewGuid(), Owner, Origin.ProjectId, Origin.OutlineId, Origin.ChapterId,
            Origin.Number, Origin.TaskId, Ready, Selected, Origin.Hash,
            trace.StagedDerived.ToDictionary(x => x.Step, x => x.PayloadHash), DateTime.UtcNow);
        Assert.True(StagedDerivedPublication.MatchesSelection(trace, Origin, Owner, Selected));
        Assert.False(StagedDerivedPublication.IsComplete(trace, Origin, Owner, Ready));
        Assert.False(StagedDerivedPublication.MatchesSelection(trace, Origin, Owner, 19));
        Assert.False(StagedDerivedPublication.MatchesSelection(trace, Origin with { TaskId = Guid.NewGuid() }, Owner, Selected));
    }
}
