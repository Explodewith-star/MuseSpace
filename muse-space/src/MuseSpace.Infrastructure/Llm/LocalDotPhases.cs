using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Agents;
using MuseSpace.Application.Services.Agents;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>Manual, owner-scoped handoff to the local Dot runtime; no HTTP transport.</summary>
public static class LocalDotPhases
{
    public const string Provider = "DotCloud";
    private static readonly AsyncLocal<Session?> Current = new();
    private static readonly AsyncLocal<string?> Phase = new();
    private static readonly AsyncLocal<Func<string, CancellationToken, Task>?> PersistWriterReply = new();
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions EvidenceWire = new(Wire)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    internal static readonly string[] Sequence =
        ["LlmGenerate", "SemanticJudge", "SummaryGround", "PostEvents", "PostCanon", "PostThreads"];
    internal const string SelectedEvidencePhase = "SelectedSourceEvidence";
    private static readonly string[] ContinuationSequence =
        ["LlmGenerate", "SemanticJudge", "SummaryGround", SelectedEvidencePhase, "PostEvents", "PostCanon", "PostThreads"];
    internal static string[] SequenceFor(int number) => number switch
    {
        1 => Sequence,
        >= 2 and <= 8 => ContinuationSequence,
        _ => throw new LocalDotHoldException()
    };

    public static bool Enabled => Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_MODE") == "isolated-ordinary-v1";

    public sealed record Scope(Guid Owner, Guid Project, Guid Outline, Guid Chapter, int Number, uint Version,
        DateTimeOffset Expires, string Mailbox);

    public static Scope? ReadScope()
    {
        if (!Enabled) return null;
        Func<string, string?> e = Environment.GetEnvironmentVariable;
        if (e("ASPNETCORE_ENVIRONMENT") != "DotCloudPrivate" || !OperatingSystem.IsLinux() ||
            !Guid.TryParseExact(e("MUSESPACE_LOCAL_DOT_OWNER"), "D", out var owner) || owner == Guid.Empty ||
            !Guid.TryParseExact(e("MUSESPACE_LOCAL_DOT_PROJECT"), "D", out var project) || project == Guid.Empty ||
            !Guid.TryParseExact(e("MUSESPACE_LOCAL_DOT_OUTLINE"), "D", out var outline) || outline == Guid.Empty ||
            !Guid.TryParseExact(e("MUSESPACE_LOCAL_DOT_CHAPTER"), "D", out var chapter) || chapter == Guid.Empty ||
            !int.TryParse(e("MUSESPACE_LOCAL_DOT_NUMBER"), out var number) || number is < 1 or > 8 ||
            !uint.TryParse(e("MUSESPACE_LOCAL_DOT_VERSION"), out var version) || version == 0 ||
            !DateTimeOffset.TryParseExact(e("MUSESPACE_LOCAL_DOT_EXPIRES_UTC"), "yyyy-MM-ddTHH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expires) ||
            e("MUSESPACE_LOCAL_DOT_MAILBOX") is not { Length: > 0 } mailbox ||
            expires <= DateTimeOffset.UtcNow || expires > DateTimeOffset.UtcNow.AddHours(1))
            throw new LocalDotHoldException();
        VerifyPrivateDirectory(mailbox);
        return new Scope(owner, project, outline, chapter, number, version, expires, mailbox);
    }

    public sealed record RecoveryApproval(Guid ParentTask, string Instruction);

    // A separate explicit window. Incomplete configuration fails closed; ordinary writer unchanged.
    public static RecoveryApproval? ReadRecovery(Scope? scope)
    {
        var parent = Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_RECOVERY_PARENT");
        var instruction = Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_RECOVERY_INSTRUCTION");
        if (parent is null && instruction is null) return null;
        if (scope is null || scope.Number != 2 || !Guid.TryParseExact(parent, "D", out var id) ||
            id != scope.Chapter || instruction is not { Length: > 0 and <= 900 } ||
            string.IsNullOrWhiteSpace(instruction) || instruction.Any(c => char.IsControl(c) &&
                c is not ('\r' or '\n' or '\t')))
            throw new LocalDotHoldException();
        return new(id, instruction.Trim());
    }

    public static bool Matches(Scope scope, Chapter chapter, Guid? user) =>
        user == scope.Owner && chapter.StoryProjectId == scope.Project && chapter.StoryOutlineId == scope.Outline &&
        chapter.Id == scope.Chapter && chapter.Number == scope.Number && chapter.Version == scope.Version;

    internal static IDisposable Bind(Scope scope, Guid taskId, Guid? requestId, Func<CancellationToken, Task<bool>> verify)
    {
        if (Current.Value is not null || taskId == Guid.Empty || requestId is null || requestId == Guid.Empty) throw new LocalDotHoldException();
        Current.Value = new Session(scope, taskId, requestId.Value, verify);
        return new Lease(() => Current.Value = null);
    }

    internal static IDisposable Stage(string label)
    {
        var old = Phase.Value;
        Phase.Value = label;
        return new Lease(() => Phase.Value = old);
    }

    internal static bool HasSession => Current.Value is not null;

    // The native Writer reply is durable in the application's write-once trace before
    // it is acknowledged/consumed or scrubbed from its private mailbox. No legacy
    // external Writer invokes this callback; no extra ticket or fallback is authorized.
    internal static IDisposable BeforeWriterConsume(Func<string, CancellationToken, Task> persist)
    {
        if (PersistWriterReply.Value is not null) throw new LocalDotHoldException();
        PersistWriterReply.Value = persist ?? throw new ArgumentNullException(nameof(persist));
        return new Lease(() => PersistWriterReply.Value = null);
    }

    // Private structure runs must present the original DraftOrigin from the exact scoped post job,
    // not a caller-provided new generic request identifier. The shared AgentRun table cannot safely
    // carry this manuscript; the original proof/trace and stage seal remain authoritative.
    internal static void PinStructuralAgentContext(AgentRunContext context, DraftOrigin? origin)
    {
        if (!Enabled && !HasSession) return;
        if (Current.Value is not { } session || ReadScope() != session.Scope || origin is null ||
            origin.TaskId != session.Task || origin.ChapterId != session.Scope.Chapter ||
            origin.ProjectId != session.Scope.Project || origin.OutlineId != session.Scope.Outline ||
            origin.Number != session.Scope.Number || context.UserId != session.Scope.Owner ||
            context.ProjectId != session.Scope.Project)
            throw new LocalDotHoldException();
        context.Parameters.Add("local-dot-task", origin.TaskId.ToString("D"));
        context.Parameters.Add("local-dot-chapter", origin.ChapterId.ToString("D"));
        context.Parameters.Add("local-dot-outline", origin.OutlineId.ToString("D"));
    }

    internal static async Task RequireStructuralAgentAsync(string agentName, AgentDefinition definition,
        AgentRunContext context, CancellationToken ct)
    {
        if (!Enabled || Current.Value is not { } session || ReadScope() != session.Scope ||
            Phase.Value is not { } phase || context.UserId != session.Scope.Owner ||
            context.ProjectId != session.Scope.Project || definition.ToolNames.Count != 0 ||
            definition.Name != agentName || context.RunId == Guid.Empty ||
            !context.Parameters.TryGetValue("local-dot-task", out var task) || task != session.Task.ToString("D") ||
            !context.Parameters.TryGetValue("local-dot-chapter", out var chapter) || chapter != session.Scope.Chapter.ToString("D") ||
            !context.Parameters.TryGetValue("local-dot-outline", out var outline) || outline != session.Scope.Outline.ToString("D"))
            throw new LocalDotHoldException();
        var exact = phase switch
        {
            "PostEvents" => ChapterEventExtractionAgentDefinition.AgentName,
            "PostCanon" => CanonFactExtractionAgentDefinition.AgentName,
            "PostThreads" => PlotThreadTrackingAgentDefinition.AgentName,
            _ => null
        };
        if (exact is null || agentName != exact || !await session.Verify(ct)) throw new LocalDotHoldException();
    }

    internal static async Task<LlmChatResult> AskAsync(string system, string user, CancellationToken ct)
    {
        if (Current.Value is not { } session || Phase.Value is not { } phase ||
            Array.IndexOf(SequenceFor(session.Scope.Number), phase) < 0 ||
            !await session.Verify(ct))
            throw new LocalDotHoldException();
        var scope = session.Scope;
        var within = DateTimeOffset.UtcNow;
        var approval = NativeFirstCaseApproval.IsConfigured ? NativeFirstCaseApproval.ReadConfigured(scope) : null;
        var approvalExpiry = approval?.ActiveExpiry ?? scope.Expires;
        var expiry = approvalExpiry < within.AddMinutes(4) ? approvalExpiry : within.AddMinutes(4);
        if (expiry <= within || string.IsNullOrWhiteSpace(system) ||
            string.IsNullOrWhiteSpace(user) || system.Contains((char)0) || user.Contains((char)0) || (long)system.Length + user.Length > 360000)
            throw new LocalDotHoldException();
        var root = scope.Mailbox;
        VerifyPrivateDirectory(root);
        var prefix = Path.Combine(root, session.Task.ToString("D") + "." + phase);
        var sequence = SequenceFor(scope.Number);
        var stagesBefore = Array.IndexOf(sequence, phase);
        if (sequence.Take(stagesBefore).Any(previous => !File.Exists(Path.Combine(root,
            session.Task.ToString("D") + "." + previous + ".consumed")))) throw new LocalDotHoldException();
        var ticket = Guid.NewGuid();
        var digest = Hash(Encoding.UTF8.GetBytes(system + (char)0 + user));
        var manifestSha = approval?.ActiveBinding.ApprovalSha256;
        var pin = new Binding(session.Task, ticket, phase, 1, scope.Owner, scope.Project, scope.Outline,
            scope.Chapter, scope.Number, scope.Version, digest, expiry, 2, session.Request, manifestSha);
        // A duplicate must not alter the first attempt's outstanding projection.
        try { Publish(prefix + ".attempt", JsonSerializer.SerializeToUtf8Bytes(pin, Wire)); }
        catch (IOException) { throw new LocalDotHoldException(); }
        catch (UnauthorizedAccessException) { throw new LocalDotHoldException(); }
        try
        {
            if (approval is not null)
            {
                var current = NativeFirstCaseApproval.ReadConfigured(scope);
                if (current.ActiveBinding != approval.ActiveBinding) throw new LocalDotHoldException();
                current.ReservePhase(session.Task, phase, ticket, digest);
            }
            if (approval?.IsSyntheticRetry == true && !await session.Verify(ct))
                throw new LocalDotHoldException();
            Publish(prefix + ".offer.json", JsonSerializer.SerializeToUtf8Bytes(new Offer(pin, system, user), Wire));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (DateTimeOffset.UtcNow < expiry && clock.Elapsed < expiry - within)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(prefix + ".reply.json"))
                {
                    var claim = Read<Claim>(prefix + ".claim.json", 8192);
                    var response = Read<Reply>(prefix + ".reply.json", 800000);
                    if (claim is null || response is null || claim.Binding != pin || response.Binding != pin ||
                        claim.ClaimId == Guid.Empty || claim.ClaimId != response.ClaimId ||
                        string.IsNullOrWhiteSpace(response.Text) || response.Text.Length > 180000 ||
                        response.ResultSha256 != Hash(Encoding.UTF8.GetBytes(response.Text)) ||
                        DateTimeOffset.UtcNow >= expiry || !await session.Verify(ct))
                        throw new LocalDotHoldException();
                    var projectionBytes = ReadExactBytes(prefix + ".projection.private.json", 2400000);
                    var projection = JsonSerializer.Deserialize<Projection>(projectionBytes, Wire);
                    var projectionSha = Hash(projectionBytes);
                    var actor = Read<ActorReceipt>(prefix + ".actor-receipt.json", 8192);
                    var order = Read<SettleOrder>(prefix + ".settle-order.json", 8192);
                    var attempt = Read<ReplyAttempt>(prefix + ".reply-attempt", 8192);
                    if (projection is null || projection.Binding != pin || projection.ClaimId != claim.ClaimId ||
                        projection.SystemPrompt != system || projection.UserPrompt != user ||
                        actor is null || actor.Binding != pin || actor.ClaimId != claim.ClaimId ||
                        actor.ProjectionSha256 != projectionSha || actor.ReplySha256 != response.ResultSha256 ||
                        actor.Bytes != Encoding.UTF8.GetByteCount(response.Text) ||
                        order is null || order.Binding != pin || order.Decision != "approved-local-dot-settle" ||
                        order.ProjectionSha256 != projectionSha || order.ReplySha256 != response.ResultSha256 ||
                        order.ExpiresUtc <= DateTimeOffset.UtcNow || order.ExpiresUtc > expiry ||
                        attempt is null || attempt.Binding != pin || attempt.ResultSha256 != response.ResultSha256)
                        throw new LocalDotHoldException();
                    if (phase == "LlmGenerate")
                    {
                        // Failure must leave no consumption receipt. The only durable copy
                        // is the exact authorized raw trace; don't retain an extra private
                        // mailbox projection indefinitely after an uncertain write.
                        var persist = PersistWriterReply.Value ?? throw new LocalDotHoldException();
                        try { await persist(response.Text, ct); }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        { throw new LocalDotHoldException(); }
                        if (DateTimeOffset.UtcNow >= expiry || !await session.Verify(ct))
                            throw new LocalDotHoldException();
                    }
                    var consumed = JsonSerializer.SerializeToUtf8Bytes(new { binding = pin, response.ResultSha256 }, Wire);
                    Publish(prefix + ".consumed", consumed);
                    DotLocalProofLedger.RecordConsumed(scope, session.Task, session.Request, manifestSha, phase, consumed);
                    if (!Scrub(prefix)) throw new LocalDotHoldException();
                    return new LlmChatResult { Content = response.Text };
                }
                await Task.Delay(300, ct);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        catch (LocalDotHoldException) { }
        catch (OperationCanceledException) { }
        try { Publish(prefix + ".hold", JsonSerializer.SerializeToUtf8Bytes(pin, Wire)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Scrub(prefix);
        throw new LocalDotHoldException();
    }

    internal static void VerifyPrivateDirectory(string dir)
    {
        if (!OperatingSystem.IsLinux()) throw new LocalDotHoldException();
        if (Native.Statx(-100, dir, 0x100, 0x8, out var own) != 0 || (own.Mask & 0x8) == 0 || own.Uid != Native.EffectiveUid())
            throw new LocalDotHoldException();
        if (!Path.IsPathFullyQualified(dir) || dir != Path.GetFullPath(dir) ||
            !Directory.Exists(dir) || File.GetUnixFileMode(dir) !=
            (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw new LocalDotHoldException();
        for (DirectoryInfo? d = new(dir); d is not null; d = d.Parent)
            if (d.LinkTarget is not null) throw new LocalDotHoldException();
    }
    internal static byte[] ReadExactBytes(string path, int limit)
    {
        if (!OperatingSystem.IsLinux()) throw new LocalDotHoldException();
        // Linux open(2) O_NOFOLLOW|O_CLOEXEC|O_NONBLOCK. Inspect the actual open file,
        // not a path stat that a different inode could replace before reading.
        var fd = Native.Open(path, 0x20000 | 0x80000 | 0x800);
        if (fd < 0) throw new LocalDotHoldException();
        using var h = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        if (Native.Statx(fd, "", 0x1000, 0x20f, out var st) != 0 ||
            (st.Mask & 0x20f) != 0x20f || st.Links != 1 || st.Uid != Native.EffectiveUid() ||
            st.Mode != 0x8180 || st.Size == 0 || st.Size > (ulong)limit)
            throw new LocalDotHoldException();
        using var input = new FileStream(h, FileAccess.Read);
        var raw = new byte[(int)st.Size];
        input.ReadExactly(raw);
        if (input.ReadByte() >= 0) throw new LocalDotHoldException();
        return raw;
    }
    internal static T? Read<T>(string path, int limit) => JsonSerializer.Deserialize<T>(ReadExactBytes(path, limit), Wire);

    public enum NativeReceiptDisposition { Unconfirmed, AwaitingWriter, Held, Consumed }

    internal static NativeReceiptDisposition ReadNativeWriterDisposition(
        NativeFirstCaseApproval.Admission admission, string replySha256, int replyBytes)
    {
        const string phase = "LlmGenerate";
        try
        {
            var scope = ReadScope() ?? throw new LocalDotHoldException();
            var approval = NativeFirstCaseApproval.ReadConfigured(scope);
            if (approval.IsSyntheticRetry || approval.Binding != admission || !approval.MatchesSealedAdmission())
                return NativeReceiptDisposition.Unconfirmed;

            var prefix = Path.Combine(scope.Mailbox, $"{admission.TaskId:D}.{phase}");
            var attempt = ReadEvidence<Binding>(prefix + ".attempt");
            if (attempt is not { Protocol: 2, Sequence: 1 } || attempt.Task != admission.TaskId ||
                attempt.Request != admission.RequestId || attempt.ManifestSha256 != admission.ApprovalSha256 ||
                attempt.Owner != admission.OwnerId || attempt.Project != admission.ProjectId ||
                attempt.Outline != admission.OutlineId || attempt.Chapter != admission.ChapterId ||
                attempt.Number != admission.ChapterNumber || attempt.Version != admission.ChapterVersion ||
                attempt.Phase != phase || attempt.ExpiresUtc == default || attempt.ExpiresUtc > scope.Expires ||
                !approval.MatchesOriginalPhaseReservation(phase, attempt.Ticket, attempt.PromptSha256))
                return NativeReceiptDisposition.Unconfirmed;

            var actor = ReadEvidence<ActorReceipt>(prefix + ".actor-receipt.json");
            var settled = ReadEvidence<ReplyAttempt>(prefix + ".reply-attempt");
            if (actor is null || actor.Binding != attempt || actor.ClaimId == Guid.Empty ||
                actor.ReplySha256 != replySha256 || actor.Bytes != replyBytes ||
                settled is null || settled.Binding != attempt || settled.ResultSha256 != replySha256)
                return NativeReceiptDisposition.Unconfirmed;

            var hold = ExistsForReadback(prefix + ".hold");
            var mailbox = ExistsForReadback(prefix + ".consumed");
            var ledgerPath = DotLocalProofLedger.ConsumptionPath(admission.TaskId, phase);
            var ledger = ExistsForReadback(ledgerPath);
            if (hold && !mailbox && !ledger && ReadEvidence<Binding>(prefix + ".hold") == attempt)
                return NativeReceiptDisposition.Held;
            var consumed = new ConsumedReceipt(attempt, replySha256);
            if (!hold && mailbox && ledger && ReadEvidence<ConsumedReceipt>(prefix + ".consumed") == consumed &&
                ReadEvidence<ConsumedReceipt>(ledgerPath) == consumed)
                return NativeReceiptDisposition.Consumed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or LocalDotHoldException)
        { /* A missing, unreadable or conflicting proof cannot resolve the original task. */ }
        return NativeReceiptDisposition.Unconfirmed;
    }

    internal static T? ReadEvidence<T>(string path)
    {
        using var doc = JsonDocument.Parse(ReadExactBytes(path, 8192));
        PersistedEvidenceJson.RequireUniqueProperties(doc.RootElement);
        return doc.RootElement.Deserialize<T>(EvidenceWire);
    }

    private static bool ExistsForReadback(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static void WriteOnce(string path, byte[] bytes)
    {
        if (!OperatingSystem.IsLinux()) throw new LocalDotHoldException();
        using var stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
            Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            Options = FileOptions.WriteThrough });
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        SyncParent(path);
    }
    internal static void Publish(string path, byte[] bytes)
    {
        var stage = path + ".publishing";
        WriteOnce(stage, bytes);
        if (Native.RenameNoReplace(-100, stage, -100, path, 1) != 0)
            throw new IOException("Private receipt atomic publication failed.");
        SyncParent(path);
    }
    private static bool Scrub(string prefix)
    {
        var clean = true;
        foreach (var name in new[] { ".offer.json", ".offer.json.publishing", ".reply.json", ".reply.json.staging",
            ".projection.private.json", ".projection.private.json.staging", ".approved-reply.txt", ".approved-reply.txt.staging" })
            try { File.Delete(prefix + name); }
            catch (IOException) { clean = false; }
            catch (UnauthorizedAccessException) { clean = false; }
        try { SyncParent(prefix); }
        catch (IOException) { clean = false; }
        return clean;
    }

    private static void SyncParent(string item)
    {
        var parent = Path.GetDirectoryName(item) ?? throw new LocalDotHoldException();
        var fd = Native.Open(parent, 0x10000 | 0x80000 | 0x20000);
        if (fd < 0) throw new IOException("Private receipt parent could not sync.");
        using var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        if (Native.Sync(fd) != 0) throw new IOException("Private receipt parent could not sync.");
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Explicit, Size=256)]
        internal struct Stamp
        {
            [FieldOffset(0)] internal uint Mask;
            [FieldOffset(16)] internal uint Links;
            [FieldOffset(20)] internal uint Uid;
            [FieldOffset(28)] internal ushort Mode;
            [FieldOffset(40)] internal ulong Size;
        }
        [DllImport("libc", EntryPoint="open", SetLastError=true)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
        [DllImport("libc", EntryPoint="statx", SetLastError=true)]
        internal static extern int Statx(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out Stamp stamp);
        [DllImport("libc", EntryPoint="renameat2", SetLastError=true)]
        internal static extern int RenameNoReplace(int olddirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath,
            int newdirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath, uint flags);
        [DllImport("libc", EntryPoint="fsync", SetLastError=true)]
        internal static extern int Sync(int fd);
        [DllImport("libc", EntryPoint="geteuid")]
        internal static extern uint EffectiveUid();
    }

    private static string Hash(byte[] input) => Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    private sealed record Session(Scope Scope, Guid Task, Guid Request, Func<CancellationToken, Task<bool>> Verify);
    private sealed record Binding(Guid Task, Guid Ticket, string Phase, int Sequence, Guid Owner, Guid Project,
        Guid Outline, Guid Chapter, int Number, uint Version, string PromptSha256, DateTimeOffset ExpiresUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Protocol,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Request,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManifestSha256);
    private sealed record Offer(Binding Binding, string SystemPrompt, string UserPrompt);
    private sealed record Claim(Binding Binding, Guid ClaimId);
    private sealed record Projection(Binding Binding, Guid ClaimId, string SystemPrompt, string UserPrompt);
    private sealed record ActorReceipt(Binding Binding, Guid ClaimId, string ProjectionSha256, string ReplySha256, int Bytes);
    private sealed record SettleOrder(Binding Binding, string Decision, DateTimeOffset ExpiresUtc, string ProjectionSha256, string ReplySha256);
    private sealed record ReplyAttempt(Binding Binding, string ResultSha256);
    private sealed record ConsumedReceipt(Binding Binding, string ResultSha256);
    private sealed record Reply(Binding Binding, Guid ClaimId, string ResultSha256, string Text);
    private sealed class Lease(Action close) : IDisposable { public void Dispose() => close(); }
}

public sealed class LocalDotHoldException : Exception
{
    public LocalDotHoldException() : base("云端子代理原任务需要核对；没有改发或外部回退。") { }
}
