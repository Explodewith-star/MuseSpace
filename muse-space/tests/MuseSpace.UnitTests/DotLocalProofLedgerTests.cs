using System.Text.Json;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Llm;
using Xunit;

namespace MuseSpace.UnitTests;

public sealed class DotLocalProofLedgerTests
{
    [Fact]
    public void PredecessorShapeRequiresExplicitContiguousDistinctExactPins()
    {
        var outline = Guid.NewGuid();
        var p = new SelectedPredecessorPin(Guid.NewGuid(), outline, 1, Guid.NewGuid(), 45,
            new string('A', 64), new string('B', 64));
        Assert.True(DotLocalProofLedger.SourceShape([], 1, outline));
        Assert.False(DotLocalProofLedger.SourceShape(null, 1, outline));
        Assert.False(DotLocalProofLedger.SourceShape([p], 1, outline));
        Assert.True(DotLocalProofLedger.SourceShape([p], 2, outline));
        Assert.False(DotLocalProofLedger.SourceShape([p with { Version = 0 }], 2, outline));
        Assert.False(DotLocalProofLedger.SourceShape([p with { SummarySha256 = "missing" }], 2, outline));
        Assert.False(DotLocalProofLedger.SourceShape([p, p with { Number = 2 }], 3, outline));
    }

    [Fact]
    public void IndependentArchiveRejectsTraceOnlyAndChangedCandidateOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("muse-synthetic-proof-");
        var rootName = "MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS";
        var saved = Environment.GetEnvironmentVariable(rootName);
        try
        {
            File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable(rootName, dir.FullName);
            var scope = new LocalDotPhases.Scope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                1, 7, DateTimeOffset.UtcNow.AddMinutes(2), dir.FullName + "-separate-synthetic-mailbox");
            var task = Guid.NewGuid();
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var prompt = new string('A', 64);
            var output = new string('B', 64);
            var draft = new string('C', 64);
            var rowHash = new string('D', 64);
            var candidates = new[] { "events", "facts", "threads" }.Select(step => new StagedDerivedOutput(
                step, scope.Owner, scope.Project, scope.Outline, scope.Chapter, 1, task, 8, draft, rowHash,
                JsonSerializer.SerializeToElement(Array.Empty<object>()))).ToList();
            var trace = new ChapterDraftTraceResponse { BuildVersion = "synthetic only", StagedDerived = candidates };
            bool Verify(Guid? owner = null) => DotLocalProofLedger.VerifyStages(trace, owner ?? scope.Owner, scope.Project,
                scope.Outline, scope.Chapter, 1, 7, task, []);
            Assert.False(Verify());
            DotLocalProofLedger.PinSources(scope, task, []);
            foreach (var phase in LocalDotPhases.Sequence)
            {
                var binding = new { task, ticket = Guid.NewGuid(), phase, sequence = 1,
                    scope.Owner, scope.Project, scope.Outline, scope.Chapter, scope.Number, scope.Version,
                    promptSha256 = prompt, expiresUtc = scope.Expires };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { binding, resultSha256 = output }, options);
                DotLocalProofLedger.RecordConsumed(scope, task, phase, bytes);
            }
            Assert.False(Verify()); // Raw successful model replies alone do not seal mutations.
            foreach (var stage in candidates) DotLocalProofLedger.SealStage(stage, 7, []);
            Assert.True(Verify());
            Assert.False(Verify(Guid.NewGuid()));
            candidates[0] = candidates[0] with { PayloadHash = new string('E', 64) };
            Assert.False(Verify()); // A valid-looking changed trace hash is not its original applied-output seal.
        }
        finally
        {
            Environment.SetEnvironmentVariable(rootName, saved);
            dir.Delete(recursive: true);
        }
    }
}
