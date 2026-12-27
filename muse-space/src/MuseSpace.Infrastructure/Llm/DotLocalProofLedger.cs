using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>Application-authored, append-once evidence only. A receipt cannot activate a worker or authorize any action.</summary>
public static class DotLocalProofLedger
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly (string Step, string Phase)[] Outputs =
        [("events", "PostEvents"), ("facts", "PostCanon"), ("threads", "PostThreads")];

    private sealed record Binding(Guid Task, Guid Ticket, string Phase, int Sequence, Guid Owner, Guid Project,
        Guid Outline, Guid Chapter, int Number, uint Version, string PromptSha256, DateTimeOffset ExpiresUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Protocol,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Request,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManifestSha256);
    private sealed record Consumed(Binding Binding, string ResultSha256);
    private sealed record Seal(Binding Binding, string ResultSha256, string ConsumedSha256, uint ReadyVersion,
        string DraftHash, string CandidateSha256, string SourcesSha256);
    private sealed record SelectedEvidenceSeal(Binding Binding, string ResultSha256, string ConsumedSha256,
        string SourcesSha256, string AuditSha256);
    internal sealed record Sources(Guid Owner, Guid Project, Guid Outline, Guid Chapter, int Number,
        uint Version, Guid Task, SelectedPredecessorPin[] Pins,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool RoleLifecycle=false);

    private static string Root()
    {
        var root = Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS");
        if (string.IsNullOrWhiteSpace(root)) throw new LocalDotHoldException();
        LocalDotPhases.VerifyPrivateDirectory(root);
        // The operator's mutable mailbox never hosts a publication proof.
        if (Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_MAILBOX") is { Length: > 0 } mailbox
            && (root == mailbox || root.StartsWith(mailbox + "/", StringComparison.Ordinal)
                || mailbox.StartsWith(root + "/", StringComparison.Ordinal)))
            throw new LocalDotHoldException();
        return root;
    }

    public static void AssertConfigured() => _ = Root();

    private static string Name(string root, Guid task, string suffix) =>
        Path.Combine(root, task.ToString("D") + "." + suffix);

    internal static string ConsumptionPath(Guid task, string phase) => Name(Root(), task, phase + ".consumed");

    private static string Hash(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public static void RecordConsumed(LocalDotPhases.Scope scope, Guid task, Guid request, string? manifestSha, string phase, byte[] exactReceipt)
    {
        if (exactReceipt.Length is 0 or > 8192 || !LocalDotPhases.SequenceFor(scope.Number).Contains(phase)) throw new LocalDotHoldException();
        var root = Root();
        var row = JsonSerializer.Deserialize<Consumed>(exactReceipt, Json);
        if (!Matches(row, scope.Owner, scope.Project, scope.Outline, scope.Chapter, scope.Number, scope.Version, task, phase)
            || row!.Binding.Protocol != 2 || row.Binding.Request != request || row.Binding.ManifestSha256 != manifestSha)
            throw new LocalDotHoldException();
        LocalDotPhases.Publish(Name(root, task, phase + ".consumed"), exactReceipt);
    }

    internal static void PinSources(LocalDotPhases.Scope scope, Guid task, SelectedPredecessorPin[] sources)
    {
        if (!SourceShape(sources, scope.Number, scope.Outline) || task == Guid.Empty)
            throw new LocalDotHoldException();
        var record = new Sources(scope.Owner, scope.Project, scope.Outline, scope.Chapter, scope.Number, scope.Version, task, sources, LocalIdentityPolicyPin.RoleLifecycleExecution(scope.Project,scope.Outline,scope.Chapter,scope.Number));
        LocalDotPhases.Publish(Name(Root(), task, "sources"), JsonSerializer.SerializeToUtf8Bytes(record, Json));
    }

    internal static Sources? ReadSources(Guid owner, Guid project, Guid outline, Guid chapter, int number, uint version, Guid task)
    {
        var r = LocalDotPhases.Read<Sources>(Name(Root(), task, "sources"), 32_768);
        return r is not null && r.Owner == owner && r.Project == project && r.Outline == outline && r.Chapter == chapter
            && r.Number == number && r.Version == version && r.Task == task && SourceShape(r.Pins, number, outline) ? r : null;
    }

    internal static bool SourceShape(SelectedPredecessorPin[]? pins, int number, Guid outline)
    {
        if (number is < 1 or > 8 || pins is null || pins.Length != number - 1) return false;
        return pins.Select((p, i) => p is not null && p.Number == i + 1 && p.OutlineId == outline && p.TaskId != Guid.Empty
            && p.ChapterId != Guid.Empty && p.Version != 0 && IsHash(p.FinalSha256) && IsHash(p.SummarySha256)).All(x => x)
            && pins.Select(x => x.ChapterId).Distinct().Count() == pins.Length
            && pins.Select(x => x.TaskId).Distinct().Count() == pins.Length;
    }

    private static bool Matches(Consumed? r, Guid owner, Guid project, Guid outline, Guid chapter, int number,
        uint version, Guid task, string phase) => r?.Binding is { } b && b.Task == task && b.Ticket != Guid.Empty && b.Phase == phase
            && b.Sequence == 1 && b.Owner == owner && b.Project == project && b.Outline == outline && b.Chapter == chapter
            && b.Number == number && b.Version == version && b.ExpiresUtc != default && IsHash(b.PromptSha256) && IsHash(r.ResultSha256)
            && (b.Protocol is null && b.Request is null && b.ManifestSha256 is null
                || b.Protocol == 2 && b.Request is Guid request && request != Guid.Empty &&
                   (b.ManifestSha256 is null || IsHash(b.ManifestSha256)));

    internal static void SealStage(StagedDerivedOutput stage, uint generationVersion, SelectedPredecessorPin[] expectedSources)
    {
        var phase = Outputs.Single(pair => pair.Step == stage.Step).Phase;
        var root = Root();
        var original = LocalDotPhases.Read<Consumed>(Name(root, stage.TaskId, phase + ".consumed"), 8192);
        var sources = ReadSources(stage.OwnerId, stage.ProjectId, stage.OutlineId, stage.ChapterId, stage.ChapterNumber,
            generationVersion, stage.TaskId);
        if (!Matches(original, stage.OwnerId, stage.ProjectId, stage.OutlineId, stage.ChapterId, stage.ChapterNumber,
                generationVersion, stage.TaskId, phase) || sources is null || !sources.Pins.SequenceEqual(expectedSources))
            throw new LocalDotHoldException();
        var seal = new Seal(original!.Binding, original.ResultSha256, Hash(original), stage.ReadyVersion,
            stage.TextHash, stage.PayloadHash, Hash(sources));
        LocalDotPhases.Publish(Name(root, stage.TaskId, phase + ".candidate"), JsonSerializer.SerializeToUtf8Bytes(seal, Json));
    }

    internal static void SealSelectedEvidence(LocalDotPhases.Scope scope, Guid task, SelectedSourceEvidenceAudit audit)
    {
        if (scope.Number < 2 || !SelectedEvidenceAuditBound(audit)) throw new LocalDotHoldException();
        var root = Root();
        var phase = LocalDotPhases.SelectedEvidencePhase;
        var consumed = LocalDotPhases.Read<Consumed>(Name(root, task, phase + ".consumed"), 8192);
        var sources = ReadSources(scope.Owner, scope.Project, scope.Outline, scope.Chapter, scope.Number, scope.Version, task);
        if (sources is null || !Matches(consumed, scope.Owner, scope.Project, scope.Outline, scope.Chapter,
                scope.Number, scope.Version, task, phase) || !AuditMatches(audit, sources, consumed!))
            throw new LocalDotHoldException();
        var seal = new SelectedEvidenceSeal(consumed!.Binding, consumed.ResultSha256, Hash(consumed), Hash(sources), Hash(audit));
        LocalDotPhases.Publish(Name(root, task, phase + ".evidence"), JsonSerializer.SerializeToUtf8Bytes(seal, Json));
    }

    private static bool SelectedEvidenceAuditBound(SelectedSourceEvidenceAudit audit) =>
        audit is { State: "PASS", Reason: "PASS", Pin: not null, Coverage: { Length: > 0 } } &&
        IsHash(audit.CandidateSha256) && IsHash(audit.PromptSha256) && IsHash(audit.ResultSha256);

    private static bool AuditMatches(SelectedSourceEvidenceAudit audit, Sources sources, Consumed consumed)
    {
        if (sources.Pins.Length == 0) return false;
        var p = sources.Pins[^1];
        var pin = new SelectedSourceEvidencePin(sources.Owner, sources.Project, sources.Outline, sources.Chapter,
            sources.Number, sources.Version, sources.Task, p.ChapterId, p.Number, p.Version, p.TaskId, p.FinalSha256);
        return pin == audit.Pin &&
            string.Equals(audit.PromptSha256, consumed.Binding.PromptSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(audit.ResultSha256, consumed.ResultSha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static SelectedPredecessorPin[]? VerifyFailedRecoveryParent(LocalDotPhases.Scope scope, Guid task, Guid? request,
        ChapterDraftTraceResponse trace)
    {
        var audit = trace.SelectedSourceEvidence;
        if (scope.Number != 2 || audit is not { State: "HOLD", Reason: "SOURCE_NOT_SUPPORTED", Pin: not null, Coverage: null } ||
            !IsHash(audit.CandidateSha256) || !IsHash(audit.PromptSha256) || !IsHash(audit.ResultSha256)) return null;
        var sources = ReadSources(scope.Owner, scope.Project, scope.Outline, scope.Chapter, scope.Number, scope.Version, task);
        var root = Root();
        if (sources is null || File.Exists(Name(root, task, LocalDotPhases.SelectedEvidencePhase + ".evidence")) ||
            Outputs.Any(p => File.Exists(Name(root, task, p.Phase + ".candidate")) ||
                             File.Exists(Name(root, task, p.Phase + ".consumed")))) return null;
        var tickets = new HashSet<Guid>();
        Binding? first = null;
        foreach (var phase in LocalDotPhases.SequenceFor(scope.Number).Take(4))
        {
            var row = LocalDotPhases.Read<Consumed>(Name(root, task, phase + ".consumed"), 8192);
            if (!Matches(row, scope.Owner, scope.Project, scope.Outline, scope.Chapter, scope.Number, scope.Version, task, phase) ||
                !tickets.Add(row!.Binding.Ticket) || phase == LocalDotPhases.SelectedEvidencePhase && !AuditMatches(audit, sources, row))
                return null;
            if (first is null)
            {
                first = row.Binding;
                if (first.Protocol == 2 && (first.Request != request || request is null ||
                    trace.OriginalWriterReply is not { Length: > 0 } raw ||
                    trace.OriginalWriterReplySha256 != ChapterIdentityPolicy.SHA(raw) ||
                    !string.Equals(trace.OriginalWriterReplySha256, row.ResultSha256, StringComparison.OrdinalIgnoreCase))) return null;
            }
            else if (first.Protocol != row.Binding.Protocol || first.Request != row.Binding.Request ||
                first.ManifestSha256 != row.Binding.ManifestSha256) return null;
        }
        return sources.Pins;
    }

    internal static bool VerifyEvidence(SelectedSourceEvidenceAudit? audit, Guid owner, Guid project, Guid outline,
        Guid chapter, int number, uint generationVersion, Guid task, string draftHash, SelectedPredecessorPin[] expectedSources)
    {
        if (number == 1) return audit is null && expectedSources.Length == 0;
        try
        {
            if (audit is null || !SelectedEvidenceAuditBound(audit) || audit.CandidateSha256 != draftHash) return false;
            var sources = ReadSources(owner, project, outline, chapter, number, generationVersion, task);
            if (sources is null || !sources.Pins.SequenceEqual(expectedSources)) return false;
            var phase = LocalDotPhases.SelectedEvidencePhase;
            var root = Root();
            var r = LocalDotPhases.Read<Consumed>(Name(root, task, phase + ".consumed"), 8192);
            if (!Matches(r, owner, project, outline, chapter, number, generationVersion, task, phase) ||
                !AuditMatches(audit, sources, r!)) return false;
            var seal = LocalDotPhases.Read<SelectedEvidenceSeal>(Name(root, task, phase + ".evidence"), 8192);
            return seal is not null && seal.Binding == r!.Binding && seal.ResultSha256 == r.ResultSha256 &&
                seal.ConsumedSha256 == Hash(r) && seal.SourcesSha256 == Hash(sources) && seal.AuditSha256 == Hash(audit);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or IOException
            or UnauthorizedAccessException or LocalDotHoldException) { return false; }
    }

    internal static bool VerifyStages(ChapterDraftTraceResponse trace, Guid owner, Guid project, Guid outline, Guid chapter,
        int number, uint generationVersion, Guid task, Guid? request, SelectedPredecessorPin[] expectedSources, bool roleLifecycle=false)
    {
        try
        {
            var root = Root();
            var sources = ReadSources(owner, project, outline, chapter, number, generationVersion, task);
            if (sources is null || sources.RoleLifecycle!=roleLifecycle || !sources.Pins.SequenceEqual(expectedSources) ||
                !VerifyEvidence(trace.SelectedSourceEvidence, owner, project, outline, chapter, number, generationVersion,
                    task, trace.SavedTextHash ?? string.Empty, expectedSources)) return false;
            var tickets = new HashSet<Guid>();
            Binding? writerBinding = null;
            foreach (var phase in LocalDotPhases.SequenceFor(number))
            {
                var r = LocalDotPhases.Read<Consumed>(Name(root, task, phase + ".consumed"), 8192);
                if (!Matches(r, owner, project, outline, chapter, number, generationVersion, task, phase)
                    || !tickets.Add(r!.Binding.Ticket)) return false;
                if (phase == "LlmGenerate")
                {
                    writerBinding = r.Binding;
                    if(roleLifecycle)
                    {
                        var formal=NativeFirstCaseApproval.PreparedIds(project).Outline==outline;
                        if(writerBinding.Protocol!=2||formal&&
                            (!NativeFirstCaseApproval.IsRoleAdmission(owner,project,outline,chapter,number)||
                             NativeFirstCaseApproval.ReadRetainedAdmission(task)?.ApprovalSha256!=writerBinding.ManifestSha256)||
                            !formal&&writerBinding.ManifestSha256 is not null) return false;
                    }
                    // A v2 transport ack without its exact immutable application trace
                    // cannot establish Ready. Historical sealed v1 remains readable.
                    if (writerBinding.Protocol == 2 &&
                        (writerBinding.Request != request || request is null ||
                         trace.OriginalWriterReply is not { Length: > 0 } raw ||
                         trace.OriginalWriterReplySha256 != ChapterIdentityPolicy.SHA(raw) ||
                         !string.Equals(trace.OriginalWriterReplySha256, r.ResultSha256, StringComparison.OrdinalIgnoreCase)))
                        return false;
                }
                else if (writerBinding is null || writerBinding.Protocol != r.Binding.Protocol ||
                    writerBinding.Request != r.Binding.Request ||
                    writerBinding.ManifestSha256 != r.Binding.ManifestSha256) return false;
                if(roleLifecycle && phase=="SummaryGround" && !string.Equals(trace.SummaryEvidence?.ReplySha256,r.ResultSha256,StringComparison.OrdinalIgnoreCase)) return false;
                if(roleLifecycle && phase=="SemanticJudge" && !string.Equals(trace.RoleSemanticReplySha256,r.ResultSha256,StringComparison.OrdinalIgnoreCase)) return false;
                var step = Outputs.FirstOrDefault(x => x.Phase == phase).Step;
                if (step is null) continue;
                var stage = trace.StagedDerived.SingleOrDefault(x => x.Step == step);
                var seal = LocalDotPhases.Read<Seal>(Name(root, task, phase + ".candidate"), 8192);
                if (stage is null || seal is null || seal.Binding != r.Binding || seal.ResultSha256 != r.ResultSha256
                    || seal.ConsumedSha256 != Hash(r) || seal.SourcesSha256 != Hash(sources)
                    || seal.ReadyVersion != stage.ReadyVersion || seal.DraftHash != stage.TextHash
                    || seal.CandidateSha256 != stage.PayloadHash) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or IOException
            or UnauthorizedAccessException or LocalDotHoldException)
        {
            return false;
        }
    }
}
