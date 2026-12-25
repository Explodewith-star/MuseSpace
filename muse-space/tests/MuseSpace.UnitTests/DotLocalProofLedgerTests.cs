using System.Globalization;
using System.Text.Json;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Llm;
using Xunit;

namespace MuseSpace.UnitTests;

[CollectionDefinition("Dot proof environment", DisableParallelization = true)]
public sealed class DotProofEnvironmentCollection { }

[Collection("Dot proof environment")]
public sealed class DotLocalProofLedgerTests
{
    public sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "The publication ledger requires Linux file semantics.";
        }
    }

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

    [LinuxFact]
    public void NativeRoleArchiveRequiresSealedStagesAndExactOwnerProjectAndTask()
    {
        using var archive = new ProofArchive(nativeRole: true);
        Assert.False(archive.Verify(archive.Request));
        var approval = archive.SealNativeAdmission();
        archive.PinSources();

        foreach (var phase in LocalDotPhases.SequenceFor(archive.Scope.Number))
        {
            var ticket = Guid.NewGuid();
            approval.ReservePhase(archive.Task, phase, ticket, archive.PromptHash);
            DotLocalProofLedger.RecordConsumed(archive.Scope, archive.Task, archive.Request, approval.Sha256, phase,
                archive.Receipt(phase, ticket, 2, archive.Request, approval.Sha256));
        }

        Assert.True(NativeFirstCaseApproval.VerifyCompletedBudget(archive.Task, archive.Scope.Owner,
            archive.Scope.Project, archive.Scope.Outline, archive.Scope.Chapter, archive.Scope.Number, archive.Scope.Version));
        Assert.False(archive.Verify(archive.Request));
        archive.SealStages();
        Assert.True(archive.Verify(archive.Request));
        Assert.False(archive.Verify(archive.Request, owner: Guid.NewGuid()));
        Assert.False(archive.Verify(archive.Request, project: Guid.NewGuid()));
        Assert.False(archive.Verify(archive.Request, task: Guid.NewGuid()));
        Assert.False(archive.Verify(Guid.NewGuid()));
        Assert.False(archive.Verify(null));
    }

    [LinuxFact]
    public void NewConsumptionRejectsLegacyProtocolAndMismatchedRequestOrApproval()
    {
        using var archive = new ProofArchive(nativeRole: true);
        var approval = archive.SealNativeAdmission();
        const string phase = "LlmGenerate";
        var ticket = Guid.NewGuid();
        approval.ReservePhase(archive.Task, phase, ticket, archive.PromptHash);

        void Record(byte[] receipt) => DotLocalProofLedger.RecordConsumed(archive.Scope, archive.Task,
            archive.Request, approval.Sha256, phase, receipt);

        Assert.Throws<LocalDotHoldException>(() => Record(archive.Receipt(phase, ticket, null, null, null)));
        Assert.Throws<LocalDotHoldException>(() => Record(archive.Receipt(phase, ticket, 1, archive.Request, approval.Sha256)));
        Assert.Throws<LocalDotHoldException>(() => Record(archive.Receipt(phase, ticket, 2, Guid.NewGuid(), approval.Sha256)));
        Assert.Throws<LocalDotHoldException>(() => Record(archive.Receipt(phase, ticket, 2, archive.Request, null)));
        Assert.Throws<LocalDotHoldException>(() =>
            Record(archive.Receipt(phase, ticket, 2, archive.Request, ChapterIdentityPolicy.SHA("Other approval"))));
        Assert.False(File.Exists(archive.ConsumedPath(phase)));
        Record(archive.Receipt(phase, ticket, 2, archive.Request, approval.Sha256));
        Assert.True(File.Exists(archive.ConsumedPath(phase)));
    }

    [LinuxFact]
    public void NativeRoleArchiveRejectsManifestThatDiffersFromRetainedApproval()
    {
        using var archive = new ProofArchive(nativeRole: true);
        archive.SealNativeAdmission();
        archive.PinSources();
        archive.RecordCurrentReceipts(manifest: ChapterIdentityPolicy.SHA("Other approval"));
        archive.SealStages();

        Assert.False(archive.Verify(archive.Request));
    }

    [LinuxFact]
    public void ArchiveRejectsPhasesFromDifferentRequests()
    {
        using var archive = new ProofArchive();
        archive.PinSources();
        archive.RecordCurrentReceipts(postEventsRequest: Guid.NewGuid());
        archive.SealStages();

        Assert.False(archive.Verify(archive.Request));
    }

    [LinuxFact]
    public void ArchiveRequiresExactOriginalWriterReplyAndUnchangedSealedOutput()
    {
        using var archive = new ProofArchive();
        archive.PinSources();
        archive.RecordCurrentReceipts();
        archive.SealStages();
        Assert.True(archive.Verify(archive.Request));

        var originalReply = archive.Trace.OriginalWriterReply;
        var originalDigest = archive.Trace.OriginalWriterReplySha256;
        archive.Trace.OriginalWriterReply = null;
        Assert.False(archive.Verify(archive.Request));
        archive.Trace.OriginalWriterReply = originalReply;
        archive.Trace.OriginalWriterReplySha256 = ChapterIdentityPolicy.SHA("Other digest");
        Assert.False(archive.Verify(archive.Request));
        const string otherReply = "Other synthetic writer reply";
        archive.Trace.OriginalWriterReply = otherReply;
        archive.Trace.OriginalWriterReplySha256 = ChapterIdentityPolicy.SHA(otherReply);
        Assert.False(archive.Verify(archive.Request));

        archive.Trace.OriginalWriterReply = originalReply;
        archive.Trace.OriginalWriterReplySha256 = originalDigest;
        Assert.True(archive.Verify(archive.Request));
        var stage = archive.Trace.StagedDerived[0];
        archive.Trace.StagedDerived[0] = stage with { PayloadHash = ChapterIdentityPolicy.SHA("Changed applied output") };
        Assert.False(archive.Verify(archive.Request));
    }

    [LinuxFact]
    public void ContinuationArchiveRequiresExactPredecessorAndSealedSourceAudit()
    {
        using var archive = new ProofArchive(chapterNumber: 2);
        archive.PinSources();
        archive.RecordCurrentReceipts();
        archive.SealStages();
        Assert.False(archive.Verify(archive.Request));

        var audit = Assert.IsType<SelectedSourceEvidenceAudit>(archive.Trace.SelectedSourceEvidence);
        DotLocalProofLedger.SealSelectedEvidence(archive.Scope, archive.Task, audit);
        Assert.True(archive.Verify(archive.Request));
        Assert.False(archive.Verify(archive.Request, sources: [archive.Sources[0] with { Version = 10 }]));
        Assert.False(archive.Verify(archive.Request, sources: [archive.Sources[0] with
        {
            SummarySha256 = ChapterIdentityPolicy.SHA("Different preceding summary")
        }]));
        archive.Trace.SelectedSourceEvidence = audit with { Pin = audit.Pin! with { SourceTaskId = Guid.NewGuid() } };
        Assert.False(archive.Verify(archive.Request));
    }

    [LinuxFact]
    public void AlreadySealedLegacyArchiveRemainsReadableWithoutAV2WriterTrace()
    {
        using var archive = new ProofArchive();
        archive.Trace.OriginalWriterReply = null;
        archive.Trace.OriginalWriterReplySha256 = null;
        archive.PinSources();
        foreach (var phase in LocalDotPhases.SequenceFor(archive.Scope.Number))
        {
            // A pre-v2 archive already on disk, read through the historical compatibility path.
            LocalDotPhases.Publish(archive.ConsumedPath(phase), archive.Receipt(phase, Guid.NewGuid(), null, null, null));
        }

        Assert.False(archive.Verify(null));
        archive.SealStages();
        Assert.True(archive.Verify(null));
    }

    private sealed class ProofArchive : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        private const string Candidate = "Synthetic current text.";
        private const string SourceFinal = "Synthetic preceding text.";
        private const string Summary = "Synthetic summary.";
        private const string WriterReply = "Synthetic unmodified writer reply";
        private const string SemanticReply = "Synthetic semantic review";
        private const string SummaryReply = "Synthetic summary review";
        private const string Prefix = "MUSESPACE_LOCAL_DOT_";
        private readonly DirectoryInfo directory;
        private readonly Dictionary<string, string?> savedEnvironment = new();
        private readonly bool nativeRole;
        public LocalDotPhases.Scope Scope { get; }
        public Guid Task { get; }
        public Guid Request { get; } = Guid.NewGuid();
        public string PromptHash { get; } = ChapterIdentityPolicy.SHA("Synthetic prompt");
        public SelectedPredecessorPin[] Sources { get; }
        public ChapterDraftTraceResponse Trace { get; }

        public ProofArchive(int chapterNumber = 1, bool nativeRole = false)
        {
            this.nativeRole = nativeRole;
            directory = Directory.CreateTempSubdirectory("muse-synthetic-proof-");
            try
            {
                var project = Guid.NewGuid();
                var outline = nativeRole ? NativeFirstCaseApproval.PreparedIds(project).Outline : Guid.NewGuid();
                var chapter = Guid.NewGuid();
                var expiry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());
                Scope = new(Guid.NewGuid(), project, outline, chapter, chapterNumber, 7, expiry,
                    Path.Combine(directory.FullName, "mailbox"));
                Task = chapter;
                SetEnvironment(Prefix + "PUBLICATION_PROOFS", PrivateDirectory("proofs"));
                SetEnvironment(Prefix + "MAILBOX", PrivateDirectory("mailbox"));
                SetEnvironment(Prefix + "MODE", null);
                SetEnvironment(Prefix + "ROLE_LIFECYCLE", null);
                SetEnvironment(Prefix + "FIRST_CASE_MANIFEST", null);
                SetEnvironment(Prefix + "FIRST_CASE_SHA256", null);

                var draftHash = SelectedSourceEvidenceValidator.Sha(Candidate);
                Sources = chapterNumber == 1 ? [] :
                    [new(Guid.NewGuid(), outline, 1, Guid.NewGuid(), 9, SelectedSourceEvidenceValidator.Sha(SourceFinal),
                        ChapterIdentityPolicy.SHA("Synthetic preceding summary"))];
                Trace = new()
                {
                    BuildVersion = "synthetic only",
                    OriginalWriterReply = WriterReply,
                    OriginalWriterReplySha256 = ChapterIdentityPolicy.SHA(WriterReply),
                    RoleSemanticReplySha256 = nativeRole ? ChapterIdentityPolicy.SHA(SemanticReply) : null,
                    SummaryEvidence = nativeRole
                        ? new(ChapterSummaryEvidence.Protocol, draftHash, ChapterIdentityPolicy.SHA(Summary), SummaryReply,
                            ChapterIdentityPolicy.SHA(SummaryReply), true, null)
                        : null,
                    SavedTextHash = draftHash,
                    SelectedSourceEvidence = chapterNumber == 1 ? null : BuildSourceAudit(Sources[0]),
                    StagedDerived = new[] { "events", "facts", "threads" }.Select(step => new StagedDerivedOutput(
                        step, Scope.Owner, project, outline, chapter, chapterNumber, Task, 8, draftHash,
                        ChapterIdentityPolicy.SHA("[]"), JsonSerializer.SerializeToElement(Array.Empty<object>()))).ToList()
                };
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private string PrivateDirectory(string name)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            return Directory.CreateDirectory(Path.Combine(directory.FullName, name),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
        }

        private void SetEnvironment(string name, string? value)
        {
            savedEnvironment.TryAdd(name, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, value);
        }

        public NativeFirstCaseApproval SealNativeAdmission()
        {
            var branch = NativeFirstCaseApproval.PreparedIds(Scope.Project).Branch;
            var digest = ChapterIdentityPolicy.SHA("Synthetic approval input");
            var phaseCount = LocalDotPhases.SequenceFor(Scope.Number).Length;
            var manifest = new NativeFirstCaseApproval.Manifest(3, Guid.NewGuid(), Request, Task, Scope.Owner,
                Scope.Project, branch, Scope.Outline, Scope.Chapter, Scope.Number, Scope.Version, DateTime.UtcNow.Ticks,
                digest, digest, digest, digest, Scope.Expires, phaseCount, phaseCount, []);
            var manifestText = JsonSerializer.Serialize(manifest, Json);
            var manifestPath = Path.Combine(directory.FullName, "manifest.json");
            LocalDotPhases.Publish(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));

            SetEnvironment("ASPNETCORE_ENVIRONMENT", "DotCloudPrivate");
            SetEnvironment(Prefix + "MODE", "isolated-ordinary-v1");
            SetEnvironment(Prefix + "OWNER", Scope.Owner.ToString("D"));
            SetEnvironment(Prefix + "PROJECT", Scope.Project.ToString("D"));
            SetEnvironment(Prefix + "OUTLINE", Scope.Outline.ToString("D"));
            SetEnvironment(Prefix + "CHAPTER", Scope.Chapter.ToString("D"));
            SetEnvironment(Prefix + "NUMBER", Scope.Number.ToString(CultureInfo.InvariantCulture));
            SetEnvironment(Prefix + "VERSION", Scope.Version.ToString(CultureInfo.InvariantCulture));
            SetEnvironment(Prefix + "EXPIRES_UTC", Scope.Expires.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture));
            SetEnvironment(Prefix + "FIRST_CASE_MANIFEST", manifestPath);
            SetEnvironment(Prefix + "FIRST_CASE_SHA256", ChapterIdentityPolicy.SHA(manifestText));

            var approval = NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
            approval.SealAdmission();
            return approval;
        }

        private SelectedSourceEvidenceAudit BuildSourceAudit(SelectedPredecessorPin source)
        {
            var pin = new SelectedSourceEvidencePin(Scope.Owner, Scope.Project, Scope.Outline, Scope.Chapter,
                Scope.Number, Scope.Version, Task, source.ChapterId, source.Number, source.Version, source.TaskId,
                source.FinalSha256);
            var projection = Assert.IsType<SelectedSourceEvidenceValidator.Projection>(
                SelectedSourceEvidenceValidator.Build(pin, Candidate, SourceFinal));
            var reply = JsonSerializer.Serialize(new
            {
                policyVersion = SelectedSourceEvidenceValidator.Version,
                projection.CandidateSha256,
                sourceFinalSha256 = source.FinalSha256,
                coverage = projection.Units.Select(unit => new
                {
                    unit.Index, unit.Start, unit.Length, unit.Text, kind = "new", verdict = "compatible",
                    reason = "Synthetic new text", claims = Array.Empty<object>()
                })
            }, Json);
            var audit = SelectedSourceEvidenceValidator.Evaluate(projection, Candidate, SourceFinal, reply);
            Assert.Equal("PASS", audit.State);
            return audit;
        }

        public string ConsumedPath(string phase) => Path.Combine(directory.FullName, "proofs", $"{Task:D}.{phase}.consumed");

        public byte[] Receipt(string phase, Guid ticket, int? protocol, Guid? request, string? manifest) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                binding = new
                {
                    Task, ticket, phase, sequence = 1, Scope.Owner, Scope.Project, Scope.Outline, Scope.Chapter,
                    Scope.Number, Scope.Version, promptSha256 = phase == LocalDotPhases.SelectedEvidencePhase
                        ? Trace.SelectedSourceEvidence!.PromptSha256 : PromptHash,
                    expiresUtc = Scope.Expires, protocol, request, manifestSha256 = manifest
                },
                resultSha256 = phase switch
                {
                    "LlmGenerate" => ChapterIdentityPolicy.SHA(WriterReply),
                    "SemanticJudge" => ChapterIdentityPolicy.SHA(SemanticReply),
                    "SummaryGround" => ChapterIdentityPolicy.SHA(SummaryReply),
                    LocalDotPhases.SelectedEvidencePhase => Trace.SelectedSourceEvidence!.ResultSha256,
                    _ => ChapterIdentityPolicy.SHA("Synthetic result for " + phase)
                }
            }, Json);

        public void RecordCurrentReceipts(string? manifest = null, Guid? postEventsRequest = null)
        {
            foreach (var phase in LocalDotPhases.SequenceFor(Scope.Number))
            {
                var request = phase == "PostEvents" ? postEventsRequest ?? Request : Request;
                DotLocalProofLedger.RecordConsumed(Scope, Task, request, manifest, phase,
                    Receipt(phase, Guid.NewGuid(), 2, request, manifest));
            }
        }

        public void PinSources() => DotLocalProofLedger.PinSources(Scope, Task, Sources);

        public void SealStages()
        {
            foreach (var stage in Trace.StagedDerived) DotLocalProofLedger.SealStage(stage, Scope.Version, Sources);
        }

        public bool Verify(Guid? request, Guid? owner = null, Guid? project = null, Guid? task = null,
            SelectedPredecessorPin[]? sources = null) =>
            DotLocalProofLedger.VerifyStages(Trace, owner ?? Scope.Owner, project ?? Scope.Project, Scope.Outline,
                Scope.Chapter, Scope.Number, Scope.Version, task ?? Task, request, sources ?? Sources, nativeRole);

        public void Dispose()
        {
            foreach (var (name, value) in savedEnvironment) Environment.SetEnvironmentVariable(name, value);
            directory.Delete(recursive: true);
        }
    }
}
