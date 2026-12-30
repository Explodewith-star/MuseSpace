using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;

namespace MuseSpace.Infrastructure.Llm;

public sealed partial class NativeFirstCaseApproval
{
    private const string RetryManifestPath = "MUSESPACE_NATIVE_SYNTHETIC_RETRY_MANIFEST";
    private const string RetryManifestSha = "MUSESPACE_NATIVE_SYNTHETIC_RETRY_SHA256";
    private const string RetryFeePath = "MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE";
    private const string RetryFeeSha = "MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE_SHA256";
    private static readonly ConcurrentDictionary<Guid, byte> ActiveSyntheticWorkers = new();
    private static readonly JsonSerializerOptions RetryWire = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static bool SyntheticRetryConfigured =>
        Environment.GetEnvironmentVariable(RetryManifestPath) is not null ||
        Environment.GetEnvironmentVariable(RetryManifestSha) is not null ||
        Environment.GetEnvironmentVariable(RetryFeePath) is not null ||
        Environment.GetEnvironmentVariable(RetryFeeSha) is not null;

    private sealed record RetryGrant([property: JsonRequired] Guid TaskId, [property: JsonRequired] Guid RequestId,
        [property: JsonRequired] Guid OriginalTaskId, [property: JsonRequired] Guid OriginalRequestId, [property: JsonRequired] string OriginalApprovalSha256,
        [property: JsonRequired] uint ChapterVersion, [property: JsonRequired] DateTimeOffset ExpiresUtc, [property: JsonRequired] int PhaseLimit,
        [property: JsonRequired] int CumulativePhaseLimit);

    private sealed record RetryFee([property: JsonRequired] Guid AuthorizationId, [property: JsonRequired] string RetryApprovalSha256,
        [property: JsonRequired] Guid OwnerId, [property: JsonRequired] Guid TaskId, [property: JsonRequired] Guid RequestId, [property: JsonRequired] DateTimeOffset ExpiresUtc,
        [property: JsonRequired] int PriorOccupiedUnits, [property: JsonRequired] int WriterUnits, [property: JsonRequired] int TotalUnits);

    private sealed record RetrySeal(Admission Attempt, Guid OriginalTask, Guid OriginalRequest, string OriginalApproval,
        Guid FeeAuthorization, string FeeSha256);

    private RetryGrant? _retry;
    private RetryFee? _fee;
    private string? _retrySha;
    private string? _feeSha;
    public bool IsSyntheticRetry => _retry is not null;
    internal DateTimeOffset ActiveExpiry => _retry?.ExpiresUtc ?? Value.ExpiresUtc;
    public static bool IsActiveSyntheticWorker(Guid task) => ActiveSyntheticWorkers.ContainsKey(task);

    internal IDisposable? ObserveSyntheticWorker() =>
        IsSyntheticRetry && ActiveSyntheticWorkers.TryAdd(ActiveBinding.TaskId, 0)
            ? new SyntheticWorkerObservation(ActiveBinding.TaskId)
            : null;

    private sealed class SyntheticWorkerObservation(Guid task) : IDisposable
    {
        public void Dispose() => ActiveSyntheticWorkers.TryRemove(task, out _);
    }
    public Admission ActiveBinding => _retry is null ? Binding : Binding with
    {
        TaskId = _retry.TaskId, RequestId = _retry.RequestId, ApprovalSha256 = _retrySha!,
        PhaseBudget = _retry.PhaseLimit, MaxRunPhaseCalls = _retry.CumulativePhaseLimit
    };

    // The actual host verifies the separate installed-schema and least-privilege DB pins.
    public static bool IsSyntheticRetryDatabase(string? connectionString)
    {
        var db = new NpgsqlConnectionStringBuilder(connectionString);
        return db.Host == "127.0.0.1" && db.Database?.StartsWith("muse_retry03b_", StringComparison.Ordinal) == true &&
            db.Username == "muse_retry03b_writer";
    }

    private static (T Record, string Sha256) ReadPinnedRetry<T>(string pathKey, string shaKey) where T : class
    {
        var path = Environment.GetEnvironmentVariable(pathKey);
        var sha = Environment.GetEnvironmentVariable(shaKey);
        if (path is null || !Path.IsPathFullyQualified(path) || path != Path.GetFullPath(path) || !Sha(sha))
            throw new LocalDotHoldException();
        LocalDotPhases.VerifyPrivateDirectory(Path.GetDirectoryName(path)!);
        var raw = LocalDotPhases.ReadExactBytes(path, 8192);
        Need(Hash(raw) == sha);
        using var document = JsonDocument.Parse(raw);
        PersistedEvidenceJson.RequireUniqueProperties(document.RootElement);
        return (document.RootElement.Deserialize<T>(RetryWire) ?? throw new LocalDotHoldException(), sha!);
    }

    private void LoadSyntheticRetry()
    {
        if (!SyntheticRetryConfigured) return;
        Need(IsSyntheticRetryDatabase(Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")));
        var (retry, approvalSha) = ReadPinnedRetry<RetryGrant>(RetryManifestPath, RetryManifestSha);
        var (fee, feeSha) = ReadPinnedRetry<RetryFee>(RetryFeePath, RetryFeeSha);
        var generationPhases = Value.ChapterNumber == 1 ? 3 : 4;
        Need(retry.OriginalTaskId == Value.TaskId && retry.OriginalRequestId == Value.RequestId &&
            retry.OriginalApprovalSha256 == Sha256 && retry.TaskId != Guid.Empty && retry.TaskId != Value.TaskId &&
            retry.RequestId != Guid.Empty && retry.RequestId != Value.RequestId &&
            retry.ChapterVersion == Value.ChapterVersion && retry.ExpiresUtc <= Value.ExpiresUtc &&
            retry.ExpiresUtc > DateTimeOffset.UtcNow && retry.PhaseLimit == generationPhases &&
            retry.CumulativePhaseLimit >= retry.PhaseLimit && retry.CumulativePhaseLimit <= Value.MaxRunPhaseCalls &&
            fee.AuthorizationId != Guid.Empty && fee.RetryApprovalSha256 == approvalSha && fee.OwnerId == Value.OwnerId &&
            fee.TaskId == retry.TaskId && fee.RequestId == retry.RequestId && fee.ExpiresUtc == retry.ExpiresUtc &&
            fee.WriterUnits == 1 && fee.PriorOccupiedUnits >= Value.Prior.Length && fee.PriorOccupiedUnits <= 55 &&
            fee.TotalUnits >= fee.PriorOccupiedUnits + fee.WriterUnits && fee.TotalUnits <= 55);
        (_retry, _retrySha, _fee, _feeSha) = (retry, approvalSha, fee, feeSha);
    }

    private string RetrySlot(string root) => Path.Combine(root, Value.ChapterId.ToString("D") + ".synthetic-retry.slot");
    private string RetryPhase(string root, string phase) =>
        Path.Combine(root, ActiveBinding.TaskId.ToString("D") + "." + phase + ".synthetic-retry-reserved.json");
    private RetrySeal RetryBinding => new(ActiveBinding, Value.TaskId, Value.RequestId, Sha256,
        _fee!.AuthorizationId, _feeSha!);

    public bool SyntheticRetryOccupied()
    {
        var slot = RetrySlot(ProofRoot());
        return File.Exists(slot) || File.Exists(slot + ".publishing");
    }

    public async Task<Chapter?> VerifySyntheticRetryAsync(MuseSpaceDbContext db, ChapterDraftTracker tracker,
        CancellationToken ct)
    {
        if (_retry is null || !IsSyntheticRetryDatabase(db.Database.GetConnectionString()) || !MatchesOriginalAdmission())
            return null;
        var root = ProofRoot();
        if (LocalDotPhases.Read<Admission>(Path.Combine(root, $"native-chapter-{Value.ChapterNumber}.slot"), 8192) != Binding)
            return null;
        var task = await tracker.FindRequestAsync(Value.ProjectId, Value.ChapterId, Value.RequestId, Value.OwnerId, ct);
        if (task is not { Status: BackgroundTaskStatus.Failed, StartedAt: null, FinishedAt: not null,
                FailureCode: "QUEUE_TIMEOUT" or "ENQUEUE_INTERRUPTED", CandidateText: null } ||
            task.Id != Value.TaskId || task.ChapterVersion != Value.ChapterVersion ||
            task.Provider != LocalDotPhases.Provider) return null;
        var receipt = await tracker.DescribeReceiptAsync(task, ct);
        if (receipt is not { ReceiptState: "missing", CostState: "notStarted" } ||
            await db.BackgroundTasks.AsNoTracking().AnyAsync(t => t.ChapterId == Value.ChapterId &&
                t.Id != Value.TaskId && t.Id != _retry.TaskId, ct)) return null;
        var prefix = Value.TaskId.ToString("D") + ".";
        if (Directory.EnumerateFileSystemEntries(root, prefix + "*").Any(
                p => p != AdmissionFile(root, Value.TaskId) && p != RetrySlot(root)) ||
            Directory.EnumerateFileSystemEntries(LocalDotPhases.ReadScope()!.Mailbox, prefix + "*").Any()) return null;
        VerifyBudgetPrefix(0);
        var prior = Directory.EnumerateFiles(root, "native-phase-*.slot").Count();
        if (prior + _retry.PhaseLimit > _retry.CumulativePhaseLimit)
            return null;
        return await VerifyAsync(db, false, ct);
    }

    public void SealSyntheticRetry()
    {
        Need(_retry is not null && !SyntheticRetryOccupied() && (!ContinuationBound || _continuationPreflightVerified));
        var root = ProofRoot();
        LocalDotPhases.Publish(RetrySlot(root), JsonSerializer.SerializeToUtf8Bytes(RetryBinding, Wire));
        LocalDotPhases.Publish(AdmissionFile(root, ActiveBinding.TaskId), JsonSerializer.SerializeToUtf8Bytes(ActiveBinding, Wire));
    }

    private bool MatchesSyntheticRetrySeal(string root) =>
        LocalDotPhases.Read<RetrySeal>(RetrySlot(root), 8192) == RetryBinding &&
        LocalDotPhases.Read<Admission>(AdmissionFile(root, ActiveBinding.TaskId), 8192) == ActiveBinding;

    internal static bool VerifyCompletedSyntheticRetry(string? connectionString, DraftOrigin origin, Guid owner,
        Guid request, uint generationVersion, string writerReplySha)
    {
        if (origin.TaskId == origin.ChapterId || !IsSyntheticRetryDatabase(connectionString))
            return false;

        try
        {
            if (ReadRetainedAdmission(origin.TaskId) is not { } attempt ||
                attempt.OwnerId != owner || attempt.ProjectId != origin.ProjectId ||
                attempt.OutlineId != origin.OutlineId || attempt.ChapterId != origin.ChapterId ||
                attempt.ChapterNumber != origin.Number || attempt.ChapterVersion != generationVersion ||
                attempt.RequestId != request ||
                Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS") is not { Length: > 0 } root ||
                ReadRetainedAdmission(origin.ChapterId) is not { } original)
                return false;

            var slot = LocalDotPhases.Read<RetrySeal>(Path.Combine(root, origin.ChapterId.ToString("D") + ".synthetic-retry.slot"), 8192);
            var phases = LocalDotPhases.SequenceFor(origin.Number).Take(origin.Number == 1 ? 3 : 4).ToArray();
            if (slot is null || slot.Attempt != attempt || slot.OriginalTask != original.TaskId ||
                slot.OriginalRequest != original.RequestId || slot.OriginalApproval != original.ApprovalSha256 ||
                slot.FeeAuthorization == Guid.Empty || !Sha(slot.FeeSha256) ||
                original != LocalDotPhases.Read<Admission>(Path.Combine(root, $"native-chapter-{origin.Number}.slot"), 8192) ||
                original.RequestId == request || attempt.PhaseBudget != phases.Length ||
                attempt.MaxRunPhaseCalls < phases.Length || attempt.MaxRunPhaseCalls > original.MaxRunPhaseCalls ||
                attempt != original with { TaskId = origin.TaskId, RequestId = request,
                    ApprovalSha256 = attempt.ApprovalSha256, PhaseBudget = phases.Length,
                    MaxRunPhaseCalls = attempt.MaxRunPhaseCalls })
                return false;

            var tickets = new HashSet<Guid>();
            foreach (var phase in phases)
            {
                var reservation = LocalDotPhases.Read<Reservation>(
                    Path.Combine(root, attempt.TaskId.ToString("D") + "." + phase + ".synthetic-retry-reserved.json"), 8192);
                if (reservation is null || reservation.RunId != attempt.RunId || reservation.TaskId != attempt.TaskId ||
                    reservation.Phase != phase || reservation.ApprovalSha256 != attempt.ApprovalSha256 ||
                    reservation.Ticket == Guid.Empty || !tickets.Add(reservation.Ticket) || !Sha(reservation.PromptSha256))
                    return false;
                var consumedSha = ValidateConsumption(root, attempt with { RoleProtocol = true }, reservation, 1);
                if (phase == "LlmGenerate" && !string.Equals(consumedSha, writerReplySha, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or LocalDotHoldException
            or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private void ReserveSyntheticRetryPhase(Guid task, string phase, Guid ticket, string promptHash)
    {
        var approval = ActiveBinding;
        var root = ProofRoot();
        Need(task == approval.TaskId && ticket != Guid.Empty && Sha(promptHash) && MatchesSyntheticRetrySeal(root));
        var sequence = LocalDotPhases.SequenceFor(Value.ChapterNumber);
        var index = Array.IndexOf(sequence, phase);
        Need(index >= 0 && index < approval.PhaseBudget);
        VerifyBudgetPrefix(0);
        var prior = Directory.EnumerateFiles(root, "native-phase-*.slot").Count();
        Need(prior + index + 1 <= approval.MaxRunPhaseCalls &&
            _fee!.PriorOccupiedUnits + _fee.WriterUnits <= _fee.TotalUnits);
        var allowed = sequence.Take(index).Select(p => RetryPhase(root, p)).ToHashSet(StringComparer.Ordinal);
        Need(Directory.EnumerateFiles(root, "*.synthetic-retry-reserved.json").ToHashSet(StringComparer.Ordinal).SetEquals(allowed));
        var tickets = new HashSet<Guid> { ticket };
        foreach (var previous in sequence.Take(index))
        {
            var row = LocalDotPhases.Read<Reservation>(RetryPhase(root, previous), 8192);
            Need(row is not null && row.RunId == approval.RunId && row.TaskId == task && row.Phase == previous &&
                row.ApprovalSha256 == approval.ApprovalSha256 && Sha(row.PromptSha256) && tickets.Add(row.Ticket));
            ValidateConsumption(root, approval with { RoleProtocol = true }, row!, 1);
        }
        if (ContinuationBound && index == 0) Need(MatchesContinuationWriterOffer(promptHash));
        // Only the writer reservation is a synthetic charge. Review reservations use phase capacity.
        LocalDotPhases.Publish(RetryPhase(root, phase), JsonSerializer.SerializeToUtf8Bytes(
            new Reservation(approval.RunId, task, phase, ticket, approval.ApprovalSha256, promptHash), Wire));
    }
}
