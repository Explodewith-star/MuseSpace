using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>Independent owner-approved P1 native lane. No credentials, no user-supplied prose,
/// immutable manifest and durable admission/phase budget separate from the content database.</summary>
public sealed partial class NativeFirstCaseApproval
{
    public const string Policy = "NativeFirstCaseV1";
    private const string ManifestPath = "MUSESPACE_LOCAL_DOT_FIRST_CASE_MANIFEST";
    private const string ManifestHash = "MUSESPACE_LOCAL_DOT_FIRST_CASE_SHA256";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public sealed record PriorPin(Guid ChapterId, Guid TaskId, Guid SelectionId, int Number, uint Version,
        string FinalSha256, string SummarySha256);
    public sealed record Manifest(int ContractVersion, Guid RunId, Guid RequestId, Guid TaskId, Guid OwnerId,
        Guid ProjectId, Guid BranchId, Guid OutlineId, Guid ChapterId, int ChapterNumber,
        uint ChapterVersion, long OutlineVersionUtcTicks, string GoalSha256, string PlanSummarySha256,
        string TitleSha256, string IdentityPolicySha256, DateTimeOffset ExpiresUtc, int PhaseBudget, int MaxRunPhaseCalls, PriorPin[] Prior,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Guid? SourceGrantId=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? SourceGrantSha256=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ContinuationLinkSha256=null);
    public sealed record Admission(Guid RunId, Guid RequestId, Guid TaskId, Guid OwnerId, Guid ProjectId,
        Guid BranchId, Guid OutlineId, Guid ChapterId, int ChapterNumber, uint ChapterVersion,
        string ApprovalSha256, int PhaseBudget, int MaxRunPhaseCalls,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool RoleProtocol=false,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ContinuationLinkSha256=null);
    private sealed record ConsumedBinding(Guid Task,Guid Ticket,string Phase,int Sequence,Guid Owner,Guid Project,Guid Outline,Guid Chapter,int Number,uint Version,string PromptSha256,DateTimeOffset ExpiresUtc,Guid? Request=null,string? ManifestSha256=null,int? Protocol=null);
    private sealed record Consumed(ConsumedBinding Binding,string ResultSha256);
    private static string ValidateConsumption(string root,Admission a,Reservation r,int seq)
    {
        var path=Path.Combine(root,a.TaskId.ToString("D")+"."+r.Phase+".consumed");
        var c=LocalDotPhases.Read<Consumed>(path,8192);var b=c?.Binding;
        Need(b is not null && Sha(c!.ResultSha256) && b.Task==a.TaskId && b.Ticket==r.Ticket &&
            b.Phase==r.Phase && b.Sequence==seq && b.Owner==a.OwnerId && b.Project==a.ProjectId &&
            b.Outline==a.OutlineId && b.Chapter==a.ChapterId && b.Number==a.ChapterNumber &&
            b.Version==a.ChapterVersion && b.PromptSha256==r.PromptSha256 &&
            (a.RoleProtocol ? b.Protocol==2&&b.Request==a.RequestId&&b.ManifestSha256==a.ApprovalSha256 :
               (b.Request is null||b.Request==a.RequestId)&&(b.ManifestSha256 is null||b.ManifestSha256==a.ApprovalSha256)));
        return c!.ResultSha256;
    }
    private sealed record Reservation(Guid RunId, Guid TaskId, string Phase, Guid Ticket,
        string ApprovalSha256, string PromptSha256);
    private readonly Manifest _manifest;
    public Manifest Value => _manifest;
    public string Sha256 { get; }
    public bool RoleProtocol=>Value.ContractVersion is 3 or 4 or 5;
    public bool SourceBound=>Value.ContractVersion is 4 or 5;
    public bool ContinuationBound=>Value.ContractVersion==5;
    private PreparedRoleSourceGrant.Projection? _sourceProjection;
    private PreparedContinuationSourceGrant.Projection? _continuationProjection;
    private bool _continuationPreflightVerified;
    private NativeFirstCaseApproval(Manifest manifest, string sha) { _manifest = manifest; Sha256 = sha; }
    public static (Guid Branch,Guid Outline) PreparedIds(Guid project)
    {
        Guid Id(string role){var raw=SHA256.HashData(Encoding.ASCII.GetBytes($"MuseSpace.FirstCasePreparation.v1/{role}/{project:D}/"));
            raw[6]=(byte)((raw[6]&0x0f)|0x80);raw[8]=(byte)((raw[8]&0x3f)|0x80);return new Guid(raw.AsSpan(0,16),true);}
        return (Id("branch"),Id("outline"));
    }
    public static async Task<bool> IsPreparedAsync(MuseSpaceDbContext db,Guid project,Guid chapter,CancellationToken ct)
    {
        var (branch,outline)=PreparedIds(project);
        return await db.Chapters.AsNoTracking().AnyAsync(c=>c.Id==chapter&&c.StoryProjectId==project&&c.StoryOutlineId==outline,ct);
    }
    public static bool IsConfigured => Environment.GetEnvironmentVariable(ManifestPath) is not null ||
        Environment.GetEnvironmentVariable(ManifestHash) is not null;
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public static string TextSha(string text) => Hash(Encoding.UTF8.GetBytes(text));
    private static bool Sha(string? h) => h is { Length: 64 } && h.All(c => char.IsAsciiHexDigitLower(c));
    private static void Need(bool v) { if (!v) throw new LocalDotHoldException(); }
    public static NativeFirstCaseApproval ReadConfigured(LocalDotPhases.Scope? scope)
    {
        if (!IsConfigured || !LocalDotPhases.Enabled || scope is null ||
            Environment.GetEnvironmentVariable(ManifestPath) is not { Length: > 0 } path ||
            Environment.GetEnvironmentVariable(ManifestHash) is not { } expected || !Sha(expected) ||
            !Path.IsPathFullyQualified(path) || path != Path.GetFullPath(path))
            throw new LocalDotHoldException();
        LocalDotPhases.VerifyPrivateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var raw = LocalDotPhases.ReadExactBytes(path, 32000);
            Need(Hash(raw) == expected);
            var m = JsonSerializer.Deserialize<Manifest>(raw, Wire) ?? throw new LocalDotHoldException();
            Need(m.ContractVersion is 2 or 3 or 4 or 5 && m.RunId != Guid.Empty && m.RequestId != Guid.Empty &&
                m.TaskId == m.ChapterId && m.OwnerId == scope.Owner && m.ProjectId == scope.Project &&
                m.BranchId != Guid.Empty && m.OutlineId == scope.Outline && m.ChapterId == scope.Chapter &&
                m.ChapterNumber == scope.Number && m.ChapterVersion == scope.Version &&
                m.OutlineVersionUtcTicks > 0 && m.OutlineVersionUtcTicks <= DateTime.MaxValue.Ticks &&
                Sha(m.GoalSha256) && Sha(m.PlanSummarySha256) && Sha(m.TitleSha256) && Sha(m.IdentityPolicySha256) &&
                m.ExpiresUtc == scope.Expires && m.ExpiresUtc > DateTimeOffset.UtcNow &&
                m.PhaseBudget == LocalDotPhases.SequenceFor(scope.Number).Length &&
                m.MaxRunPhaseCalls is >= 6 and <= 55 &&
                m.Prior is not null && m.Prior.Length == scope.Number - 1);
            var unique = new HashSet<Guid>();
            for (var i = 0; i < m.Prior.Length; i++)
            {
                var p = m.Prior[i];
                Need(p is not null && p.Number == i + 1 && p.ChapterId != Guid.Empty &&
                    p.TaskId != Guid.Empty && unique.Add(p.TaskId) && p.SelectionId != Guid.Empty &&
                    p.Version > 0 && Sha(p.FinalSha256) && Sha(p.SummarySha256));
            }
            var total = m.Prior.Length == 0 ? 0 : 6 + 7 * (m.Prior.Length - 1);
            Need(total + m.PhaseBudget <= m.MaxRunPhaseCalls);
            if(m.ContractVersion is 3 or 4 or 5) ValidateRoleWire(raw,m.ContractVersion);
            if(m.ContractVersion is 4 or 5) Need(m.SourceGrantId is Guid g&&g!=Guid.Empty&&Sha(m.SourceGrantSha256));
            else {
                using var oldWire=JsonDocument.Parse(raw);
                Need(m.SourceGrantId is null&&m.SourceGrantSha256 is null&&!oldWire.RootElement.EnumerateObject().Any(p=>p.Name.Equals("sourceGrantId",StringComparison.OrdinalIgnoreCase)||p.Name.Equals("sourceGrantSha256",StringComparison.OrdinalIgnoreCase)||p.Name.Equals("continuationLinkSha256",StringComparison.OrdinalIgnoreCase)));
            }
            if(m.ContractVersion==5) Need(m.ChapterNumber is >=2 and <=8 && m.MaxRunPhaseCalls==ContinuationCap(m.ChapterNumber)&&Sha(m.ContinuationLinkSha256));
            else Need(m.ContinuationLinkSha256 is null);
            var a = new NativeFirstCaseApproval(m, expected);
            _ = a.ProofRoot(scope);
            a.LoadSyntheticRetry();
            return a;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or
            ArgumentException or FormatException) { throw new LocalDotHoldException(); }
    }

    private static void ValidateRoleWire(byte[] raw,int version)
    {
        using var doc=JsonDocument.Parse(raw);
        static bool Exact(JsonElement item,string[] keys)
        {
            if(item.ValueKind!=JsonValueKind.Object)return false;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in item.EnumerateObject())if(!seen.Add(property.Name))return false;
            return seen.SetEquals(keys);
        }
        string[] keys=["contractVersion","runId","requestId","taskId","ownerId","projectId","branchId","outlineId",
            "chapterId","chapterNumber","chapterVersion","outlineVersionUtcTicks","goalSha256","planSummarySha256","titleSha256",
            "identityPolicySha256","expiresUtc","phaseBudget","maxRunPhaseCalls","prior"];
        Need(Exact(doc.RootElement,version switch {5=>[..keys,"sourceGrantId","sourceGrantSha256","continuationLinkSha256"],4=>[..keys,"sourceGrantId","sourceGrantSha256"],_=>keys}));
        var prior=doc.RootElement.GetProperty("prior");
        Need(prior.ValueKind==JsonValueKind.Array&&prior.EnumerateArray().All(p=>Exact(p,
            ["chapterId","taskId","selectionId","number","version","finalSha256","summarySha256"])));
    }

    private string ProofRoot(LocalDotPhases.Scope? scope = null)
    {
        if (Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS") is not { Length: > 0 } root)
            throw new LocalDotHoldException();
        LocalDotPhases.VerifyPrivateDirectory(root);
        scope ??= LocalDotPhases.ReadScope();
        if (scope is not null && (root == scope.Mailbox ||
            root.StartsWith(scope.Mailbox + "/", StringComparison.Ordinal) ||
            scope.Mailbox.StartsWith(root + "/", StringComparison.Ordinal))) throw new LocalDotHoldException();
        return root;
    }
    private static string AdmissionFile(string root, Guid task) => Path.Combine(root, task.ToString("D") + ".native-admission.json");
    private static string PhaseFile(string root, Guid task, string phase) =>
        Path.Combine(root, task.ToString("D") + "." + phase + ".native-reserved.json");

    internal bool MatchesOriginalPhaseReservation(string phase, Guid ticket, string promptSha)
    {
        var index = Array.IndexOf(LocalDotPhases.SequenceFor(Value.ChapterNumber), phase);
        if (index < 0 || ticket == Guid.Empty || !Sha(promptSha)) return false;
        var root = ProofRoot();
        var position = (Value.ChapterNumber == 1 ? 0 : 6 + 7 * (Value.ChapterNumber - 2)) + index + 1;
        var expected = new Reservation(Value.RunId, Value.TaskId, phase, ticket, Sha256, promptSha);
        return LocalDotPhases.ReadEvidence<Reservation>(PhaseFile(root, Value.TaskId, phase)) == expected &&
            LocalDotPhases.ReadEvidence<Reservation>(Path.Combine(root, $"native-phase-{position}.slot")) == expected;
    }

    public Admission Binding => new(Value.RunId, Value.RequestId, Value.TaskId, Value.OwnerId,
        Value.ProjectId, Value.BranchId, Value.OutlineId, Value.ChapterId, Value.ChapterNumber,
        Value.ChapterVersion, Sha256, Value.PhaseBudget, Value.MaxRunPhaseCalls,RoleProtocol,Value.ContinuationLinkSha256);
    public bool AdmissionExists() => File.Exists(AdmissionFile(ProofRoot(), Value.TaskId)) || File.Exists(Path.Combine(ProofRoot(),$"native-chapter-{Value.ChapterNumber}.slot"));
    private sealed record RunPin(Guid Run,Guid Owner,Guid Project,Guid Branch,Guid Outline,int Max,string Root,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool RoleProtocol=false);
    private RunPin RunBinding => new(Value.RunId,Value.OwnerId,Value.ProjectId,Value.BranchId,Value.OutlineId,Value.MaxRunPhaseCalls,ProofRoot(),RoleProtocol);
    private void CheckRun(bool create)
    {
        var path=Path.Combine(ProofRoot(),"native-run.json");
        if(ContinuationBound){ _=ReadContinuationChain(ProofRoot(),Binding,Value); return; }
        if(!File.Exists(path))
        {
            Need(Value.ChapterNumber==1);
            if(create) LocalDotPhases.Publish(path,JsonSerializer.SerializeToUtf8Bytes(RunBinding,Wire));
            else return;
        }
        Need(LocalDotPhases.Read<RunPin>(path,8192)==RunBinding);
    }
    public void SealAdmission()
    {
        Need(!AdmissionExists()&&(!SourceBound||(!ContinuationBound&&_sourceProjection is not null)||(ContinuationBound&&_continuationProjection is not null&&_continuationPreflightVerified)));
        CheckRun(true);
        VerifyBudgetPrefix(0);
        LocalDotPhases.Publish(Path.Combine(ProofRoot(),$"native-chapter-{Value.ChapterNumber}.slot"),JsonSerializer.SerializeToUtf8Bytes(Binding,Wire));
        LocalDotPhases.Publish(AdmissionFile(ProofRoot(), Value.TaskId), JsonSerializer.SerializeToUtf8Bytes(Binding, Wire));
    }
    private bool MatchesOriginalAdmission() =>
        LocalDotPhases.Read<Admission>(AdmissionFile(ProofRoot(), Value.TaskId), 8192) == Binding;

    public bool MatchesSealedAdmission()
    {
        try { return IsSyntheticRetry ? MatchesSyntheticRetrySeal(ProofRoot()) : MatchesOriginalAdmission(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or LocalDotHoldException) { return false; }
    }
    public static Admission? ReadRetainedAdmission(Guid task)
    {
        try
        {
            if (Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS") is not { Length: > 0 } root)
                return null;
            LocalDotPhases.VerifyPrivateDirectory(root);
            var r = LocalDotPhases.Read<Admission>(AdmissionFile(root, task), 8192);
            return r?.TaskId == task && Sha(r.ApprovalSha256) ? r : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or LocalDotHoldException) { return null; }
    }
    // Native role authority is retained from the original sealed admission, never an ordinary role flag.
    public static bool IsRoleAdmission(Guid owner,Guid project,Guid outline,Guid chapter,int number)
    {
        if(PreparedIds(project).Outline!=outline) return false;
        var a=ReadRetainedAdmission(chapter);
        return a is {RoleProtocol:true}&&a.OwnerId==owner&&a.ProjectId==project&&a.OutlineId==outline&&a.ChapterId==chapter&&
            a.TaskId==chapter&&a.ChapterNumber==number&&a.BranchId==PreparedIds(project).Branch;
    }

    public bool MatchesTask(BackgroundTaskRecord task) =>
        task.Id == ActiveBinding.TaskId && task.UserId == Value.OwnerId && task.StoryProjectId == Value.ProjectId &&
        task.ChapterId == Value.ChapterId && task.RequestId == ActiveBinding.RequestId &&
        task.ChapterVersion == Value.ChapterVersion && task.Provider == LocalDotPhases.Provider &&
        task.TaskType == BackgroundTaskType.ChapterDraftGeneration && MatchesSealedAdmission();

    // Immutable append-only reservations. Prior selected chapters consume exactly their permitted slots;
    // only the next phase in this manifest can reserve. An abandoned ticket remains counted, never replayed.
    public void VerifyBudgetPrefix(int next)
    {
        var root = ProofRoot();
        CheckRun(false);
        var allowed = new HashSet<string>(StringComparer.Ordinal);var tickets=new HashSet<Guid>();
        foreach (var prior in Value.Prior)
        {
            var admission = LocalDotPhases.Read<Admission>(AdmissionFile(root, prior.TaskId), 8192);
            Need(admission is not null && LocalDotPhases.Read<Admission>(Path.Combine(root,$"native-chapter-{prior.Number}.slot"),8192)==admission && admission.RunId == Value.RunId && admission.OwnerId == Value.OwnerId &&
                admission.ProjectId == Value.ProjectId && admission.BranchId == Value.BranchId &&
                admission.OutlineId == Value.OutlineId && admission.ChapterId == prior.ChapterId &&
                admission.ChapterNumber == prior.Number && admission.MaxRunPhaseCalls == (ContinuationBound?ContinuationCap(prior.Number):Value.MaxRunPhaseCalls)&&admission.RoleProtocol==RoleProtocol);
            foreach (var phase in LocalDotPhases.SequenceFor(prior.Number))
            {
                var p = PhaseFile(root, prior.TaskId, phase);
                var r = LocalDotPhases.Read<Reservation>(p, 8192);
                Need(r is not null && r.RunId == Value.RunId && r.TaskId == prior.TaskId &&
                    r.Phase == phase && r.ApprovalSha256 == admission!.ApprovalSha256 &&
                    r.Ticket != Guid.Empty && Sha(r.PromptSha256) &&
                    File.Exists(Path.Combine(root, prior.TaskId.ToString("D") + "." + phase + ".consumed")));
                Need(tickets.Add(r!.Ticket));
                ValidateConsumption(root,admission!,r!,1);
                var ordinal=(prior.Number==1?0:6+7*(prior.Number-2))+Array.IndexOf(LocalDotPhases.SequenceFor(prior.Number),phase)+1;
                Need(LocalDotPhases.Read<Reservation>(Path.Combine(root,$"native-phase-{ordinal}.slot"),8192)==r);
                allowed.Add(p);
            }
        }
        foreach (var phase in LocalDotPhases.SequenceFor(Value.ChapterNumber).Take(next))
        {
            var p = PhaseFile(root, Value.TaskId, phase);
            var r = LocalDotPhases.Read<Reservation>(p, 8192);
            Need(r is not null && r.RunId == Value.RunId && r.TaskId == Value.TaskId &&
                r.Phase == phase && r.ApprovalSha256 == Sha256 && r.Ticket != Guid.Empty &&
                Sha(r.PromptSha256) && File.Exists(Path.Combine(root, Value.TaskId.ToString("D") + "." + phase + ".consumed")));
            Need(tickets.Add(r!.Ticket));
            ValidateConsumption(root,Binding,r!,1);
            if(ContinuationBound && phase==LocalDotPhases.SequenceFor(Value.ChapterNumber)[0])Need(ReadContinuationChain(root,Binding,Value).WriterOfferSha256Expected==r!.PromptSha256);
            var ordinal=(Value.ChapterNumber==1?0:6+7*(Value.ChapterNumber-2))+Array.IndexOf(LocalDotPhases.SequenceFor(Value.ChapterNumber),phase)+1;
            Need(LocalDotPhases.Read<Reservation>(Path.Combine(root,$"native-phase-{ordinal}.slot"),8192)==r);
            allowed.Add(p);
        }
        // The proof directory belongs to this one run. Unknown/replayed reservations cannot increase budget.
        Need(Directory.EnumerateFiles(root, "*.native-reserved.json").All(allowed.Contains));
        Need(Directory.EnumerateFiles(root,"native-phase-*.slot").Count()==allowed.Count);
        if(ContinuationBound)Need(Directory.EnumerateFiles(root,"native-continuation-*.json").ToHashSet(StringComparer.Ordinal).SetEquals(Enumerable.Range(2,Value.ChapterNumber-1).Select(n=>ContinuationFile(root,n))));
        var hasOriginal = IsSyntheticRetry ? MatchesOriginalAdmission() : MatchesSealedAdmission();
        Need(Directory.EnumerateFiles(root,"native-chapter-*.slot").Count()==Value.Prior.Length+(hasOriginal?1:0));
        Need(allowed.Count + 1 <= Value.MaxRunPhaseCalls);
    }
    internal void ReservePhase(Guid task, string phase, Guid ticket, string promptHash)
    {
        if (IsSyntheticRetry)
        {
            ReserveSyntheticRetryPhase(task, phase, ticket, promptHash);
            return;
        }
        Need(task == Value.TaskId && ticket != Guid.Empty && Sha(promptHash) && MatchesSealedAdmission());
        var index = Array.IndexOf(LocalDotPhases.SequenceFor(Value.ChapterNumber), phase);
        Need(index >= 0 && index < Value.PhaseBudget);
        VerifyBudgetPrefix(index);
        if(ContinuationBound && index==0) Need(ReadContinuationChain(ProofRoot(),Binding,Value).WriterOfferSha256Expected==promptHash);
        var ordinal=(Value.ChapterNumber==1?0:6+7*(Value.ChapterNumber-2))+index+1;
        LocalDotPhases.Publish(Path.Combine(ProofRoot(),$"native-phase-{ordinal}.slot"),
            JsonSerializer.SerializeToUtf8Bytes(new Reservation(Value.RunId,task,phase,ticket,Sha256,promptHash),Wire));
        LocalDotPhases.Publish(PhaseFile(ProofRoot(), task, phase),
            JsonSerializer.SerializeToUtf8Bytes(new Reservation(Value.RunId, task, phase, ticket, Sha256, promptHash), Wire));
    }

    public static bool VerifyCompletedBudget(Guid task,Guid owner,Guid project,Guid outline,Guid chapter,int number,uint version)
    {
        // Ordinary M4 remains on existing proof protocol. Deterministic preparation identity is durable
        // and therefore cannot fall back when the formal environment is absent.
        var prepared=PreparedIds(project);
        if(prepared.Outline!=outline) return true;
        try
        {
            var current=ReadRetainedAdmission(task);
            if(current is null || current.TaskId!=task || current.OwnerId!=owner || current.ProjectId!=project ||
                current.BranchId!=prepared.Branch || current.OutlineId!=outline || current.ChapterId!=chapter ||
                current.ChapterNumber!=number || current.ChapterVersion!=version || current.PhaseBudget!=LocalDotPhases.SequenceFor(number).Length) return false;
            if(Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS") is not {Length:>0} root) return false;
            LocalDotPhases.VerifyPrivateDirectory(root);
            var pin=LocalDotPhases.Read<RunPin>(Path.Combine(root,"native-run.json"),8192);
            var linked=current.ContinuationLinkSha256 is not null;
            if(linked){if(number<2||number>8||current.MaxRunPhaseCalls!=ContinuationCap(number))return false;_=ReadContinuationChain(root,current,null);}
            else if(pin!=new RunPin(current.RunId,owner,project,prepared.Branch,outline,current.MaxRunPhaseCalls,root,current.RoleProtocol)) return false;
            var ordinal=0;var tickets=new HashSet<Guid>(); var tasks=new HashSet<Guid>();
            for(var n=1;n<=number;n++)
            {
                var a=LocalDotPhases.Read<Admission>(Path.Combine(root,$"native-chapter-{n}.slot"),8192);
                if(a is null || a.RunId!=current.RunId || a.OwnerId!=owner || a.ProjectId!=project || a.BranchId!=prepared.Branch ||
                   a.OutlineId!=outline || a.ChapterNumber!=n || a.TaskId!=a.ChapterId || a.PhaseBudget!=LocalDotPhases.SequenceFor(n).Length ||
                   a.MaxRunPhaseCalls!=(linked?ContinuationCap(n):current.MaxRunPhaseCalls) || a.RoleProtocol!=current.RoleProtocol || !Sha(a.ApprovalSha256) || !tasks.Add(a.TaskId) ||
                   a!=LocalDotPhases.Read<Admission>(AdmissionFile(root,a.TaskId),8192) || n==number && a!=current) return false;
                foreach(var phase in LocalDotPhases.SequenceFor(n))
                {
                    var r=LocalDotPhases.Read<Reservation>(PhaseFile(root,a.TaskId,phase),8192);ordinal++;
                    if(r is null || r.RunId!=a.RunId || r.TaskId!=a.TaskId || r.ApprovalSha256!=a.ApprovalSha256 ||
                       r.Phase!=phase || r.Ticket==Guid.Empty || !tickets.Add(r.Ticket) || !Sha(r.PromptSha256) ||
                       r!=LocalDotPhases.Read<Reservation>(Path.Combine(root,$"native-phase-{ordinal}.slot"),8192)) return false;
                    ValidateConsumption(root,a,r,1);
                    if(linked&&n>=2&&phase==LocalDotPhases.SequenceFor(n)[0]&&ReadContinuationLink(root,n).Value.WriterOfferSha256Expected!=r.PromptSha256)return false;
                }
            }
            return ordinal==(number==1?6:6+7*(number-1)) && ordinal<=current.MaxRunPhaseCalls;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or LocalDotHoldException or ArgumentException)
        {return false;}
    }

    public async Task<Chapter?> VerifyAsync(MuseSpaceDbContext db, bool post, CancellationToken ct)
    {
        var m = Value;
        if(SourceBound){_sourceProjection=null;_continuationProjection=null;_continuationPreflightVerified=false;}
        PreparedRoleSourceGrant.Projection? verifiedProjection=null;
        PreparedContinuationSourceGrant.Projection? verifiedContinuation=null;
        if(RoleProtocol&&PreparedIds(m.ProjectId)!=(m.BranchId,m.OutlineId))return null;
        if (DateTimeOffset.UtcNow >= m.ExpiresUtc || !await db.StoryProjects.AsNoTracking().AnyAsync(p =>
            p.Id == m.ProjectId && p.UserId == m.OwnerId && (!SourceBound || p.OutlineType == "原创主线"), ct) ||
            !await db.OutlineChains.AsNoTracking().AnyAsync(b => b.Id == m.BranchId && b.StoryProjectId == m.ProjectId && b.Mode == GenerationMode.Original, ct) ||
            !await db.StoryOutlines.AsNoTracking().AnyAsync(o => o.Id == m.OutlineId && o.StoryProjectId == m.ProjectId &&
                o.ChainId == m.BranchId && o.ChainIndex == 1 && o.IsDefault && o.Mode == GenerationMode.Original &&
                o.PreviousOutlineId == null && o.SourceNovelId == null &&
                (!SourceBound || (o.SourceRangeStart == null && o.SourceRangeEnd == null &&
                    (o.BranchTopic == null || o.BranchTopic == "") && (o.ContinuationAnchor == null || o.ContinuationAnchor == ""))) &&
                o.UpdatedAt == new DateTime(m.OutlineVersionUtcTicks, DateTimeKind.Utc), ct)) return null;
        if(SourceBound&&await db.StoryOutlines.AsNoTracking().AnyAsync(o=>o.StoryProjectId==m.ProjectId&&o.Id!=m.OutlineId,ct))return null;
        if (await db.Chapters.AsNoTracking().AnyAsync(c => c.StoryProjectId == m.ProjectId &&
            (c.StoryOutlineId != m.OutlineId || c.Number > m.ChapterNumber), ct)) return null;
        var c = await db.Chapters.AsNoTracking().SingleOrDefaultAsync(c => c.Id == m.ChapterId &&
            c.StoryProjectId == m.ProjectId && c.StoryOutlineId == m.OutlineId && c.Number == m.ChapterNumber, ct);
        if (c is null || c.IdentityPolicyStale || c.IdentityPolicyJson is null || ChapterIdentityPolicy.Read(c.IdentityPolicyJson)?.Version!=(RoleProtocol?2:1) || ChapterIdentityPolicy.SHA(c.IdentityPolicyJson) != m.IdentityPolicySha256 || c.Goal is null || c.Summary is null || c.Title is null ||
            TextSha(c.Goal) != m.GoalSha256 || TextSha(c.Summary) != m.PlanSummarySha256 || TextSha(c.Title) != m.TitleSha256 ||
            (!post && (c.Version != m.ChapterVersion || c.Status != ChapterStatus.Planned || c.DraftText is not null ||
                c.FinalText is not null || c.DraftSummary is not null || c.LastDraftTaskId is not null)) ||
            (post && (c.Status != ChapterStatus.Drafting || c.LastDraftTaskId != m.TaskId ||
                string.IsNullOrWhiteSpace(c.DraftText) || c.FinalText is not null))) return null;
        // Marker is durable: removal of runtime config cannot permit a legacy manifest on this new source-bound project.
        var marked=await PreparedRoleSourceGrant.IsMarkedAsync(db,m.ProjectId,ct);
        if(marked!=SourceBound) return null;
        if(SourceBound){
            if(!string.IsNullOrEmpty(c.Conflict)||!string.IsNullOrEmpty(c.EmotionCurve)||
                c.KeyCharacterIds?.Count>0||c.MustIncludePoints?.Count>0||c.AllowedRevealLevel.HasValue||c.SourceSuggestionId.HasValue)return null;
            if(m.SourceGrantId is not Guid grant||m.SourceGrantSha256 is null)return null;
            if(ContinuationBound){
                var link=ReadContinuationChain(ProofRoot(),Binding,m);
                verifiedContinuation=await PreparedContinuationSourceGrant.VerifyAsync(db,c,m.OwnerId,m.ProjectId,m.OutlineId,m.ChapterVersion,grant,m.SourceGrantSha256,link.ApprovalAuditRef,m.Prior,ct);
                if(verifiedContinuation is null)return null;
            }else{
                if(m.ChapterNumber!=1)return null;
                var projection=await PreparedRoleSourceGrant.VerifyAsync(db,c,m.OwnerId,m.ProjectId,m.OutlineId,m.ChapterVersion,grant,m.SourceGrantSha256,ct);
                if(projection is null)return null;
                verifiedProjection=projection;
            }
        }
        if(ContinuationBound){var priorTasks=m.Prior.Select(p=>p.TaskId).ToArray();var retryTask=_retry?.TaskId;if(await db.BackgroundTasks.AsNoTracking().AnyAsync(t=>t.StoryProjectId==m.ProjectId&&t.Id!=m.TaskId&&t.Id!=retryTask&&!priorTasks.Contains(t.Id),ct))return null;}
        var previous = await db.Chapters.AsNoTracking().Where(x => x.StoryProjectId == m.ProjectId &&
            x.StoryOutlineId == m.OutlineId && x.Number < m.ChapterNumber).OrderBy(x => x.Number).ToListAsync(ct);
        if (previous.Count != m.Prior.Length) return null;
        for (var i = 0; i < previous.Count; i++)
        {
            var p = previous[i];var pin = m.Prior[i];
            if (p.Id != pin.ChapterId || p.Number != pin.Number || p.Version != pin.Version ||
                p.Status != ChapterStatus.Finalized || p.LastDraftTaskId != pin.TaskId ||
                p.FinalText is null || p.FinalText != p.DraftText || p.DraftSummary is null ||
                TextSha(p.FinalText) != pin.FinalSha256 || TextSha(p.DraftSummary) != pin.SummarySha256)
                return null;
            var t = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == pin.TaskId &&
                x.UserId == m.OwnerId && x.StoryProjectId == m.ProjectId && x.ChapterId == p.Id &&
                x.Provider == LocalDotPhases.Provider && x.TaskType == BackgroundTaskType.ChapterDraftGeneration &&
                x.Status == BackgroundTaskStatus.Completed && !x.PostProcessingPending &&
                x.PostProcessingWarning == null && x.TraceWarning == null && x.FailureCode == null, ct);
            var raw = await db.ChapterDraftTraces.AsNoTracking().Where(x => x.TaskId == pin.TaskId)
                .Select(x => x.Payload).SingleOrDefaultAsync(ct);
            if (t is null || raw is null || !await Jobs.StagedDerivedPublication.IsSelectedAsync(db,m.OwnerId,m.ProjectId,m.OutlineId,p.Id,ct)) return null;
            try
            {
                var pub = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(raw,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))?.DerivedPublication;
                if (pub is null || pub.Id != pin.SelectionId || pub.TaskId != pin.TaskId || pub.OwnerId != m.OwnerId ||
                    pub.ProjectId != m.ProjectId || pub.OutlineId != m.OutlineId || pub.ChapterId != p.Id ||
                    pub.SelectedVersion != pin.Version || !string.Equals(pub.TextHash,pin.FinalSha256,StringComparison.OrdinalIgnoreCase)) return null;
            }
            catch (JsonException) { return null; }
        }
        if(RoleProtocol && (!await Jobs.StagedDerivedPublication.ValidateRolePriorChainAsync(db,m.OwnerId,m.ProjectId,m.OutlineId,
            m.ChapterId,m.ChapterNumber,ChapterIdentityPolicy.Read(c.IdentityPolicyJson)!,ct))) return null;
        if(SourceBound){_sourceProjection=verifiedProjection;_continuationProjection=verifiedContinuation;}
        return c;
    }
    internal static async Task<List<T>> SelectedRowsAsync<T>(MuseSpaceDbContext db,string step,Func<T,Guid> key)
    {
        var a=ReadConfigured(LocalDotPhases.ReadScope());
        if (!a.MatchesSealedAdmission() || await a.VerifyAsync(db,true,CancellationToken.None) is null)
            throw new LocalDotHoldException();
        var ids=new HashSet<Guid>();var rows=new List<T>();
        var opts=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach(var pin in a.Value.Prior)
        {
            var raw=await db.ChapterDraftTraces.AsNoTracking().Where(t=>t.TaskId==pin.TaskId)
                .Select(t=>t.Payload).SingleAsync();
            var trace=JsonSerializer.Deserialize<ChapterDraftTraceResponse>(raw,opts) ?? throw new LocalDotHoldException();
            var stage=trace.StagedDerived.Single(x=>x.Step==step);
            if(trace.DerivedPublication is not { } pub || !pub.StageHashes.TryGetValue(step,out var sha) || sha!=stage.PayloadHash)
                throw new LocalDotHoldException();
            foreach(var item in stage.Payload.Deserialize<T[]>(opts) ?? throw new LocalDotHoldException())
                {if(!ids.Add(key(item))) throw new LocalDotHoldException();rows.Add(item);}
        }
        return rows;
    }
    public ChapterContract WriterContract(Chapter c)
    {
        Need(c.Id == Value.ChapterId && c.Goal is not null && c.Summary is not null &&
            TextSha(c.Goal) == Value.GoalSha256 && TextSha(c.Summary) == Value.PlanSummarySha256&&(!SourceBound||(!ContinuationBound&&_sourceProjection is not null)||(ContinuationBound&&_continuationProjection is not null)));
        if(ContinuationBound)
        {
            var continuation=_continuationProjection??throw new LocalDotHoldException();
            Need(c.Number==continuation.Number&&!c.IdentityPolicyStale&&PreparedContinuationSourceGrant.MatchesFields(continuation,c.Title,c.Goal,c.Summary,c.IdentityPolicyJson));
            return PreparedContinuationSourceGrant.BuildWriterContract(Value.ProjectId,Value.OutlineId,Value.ChapterId,continuation);
        }
        if(SourceBound)
        {
            var p=_sourceProjection??throw new LocalDotHoldException();
            Need(PreparedRoleSourceGrant.MatchesChapter(p,c));
            return PreparedRoleSourceGrant.BuildWriterContract(Value.ProjectId,Value.OutlineId,Value.ChapterId,p);
        }
        return new ChapterContract { ProjectId = Value.ProjectId, OutlineId = Value.OutlineId,
            ChapterId = Value.ChapterId, ChapterNumber = Value.ChapterNumber, ChapterTitle = c.Title,
            SceneGoal = c.Goal, PlanSummary = c.Summary, IdentityPolicy = ChapterIdentityPolicy.Read(c.IdentityPolicyJson) ?? throw new LocalDotHoldException(), MustIncludePoints = ChapterIdentityPolicy.Read(c.IdentityPolicyJson)!.RequiredActions.Concat(ChapterIdentityPolicy.Read(c.IdentityPolicyJson)!.RequiredIdentityChecks()).Concat(RoleProtocol?ChapterIdentityPolicy.Read(c.IdentityPolicyJson)!.RequiredRoleActionChecks():Enumerable.Empty<string>()).ToArray(), GenerationMode = GenerationMode.Original,
            ContinuitySourcePolicy = Policy };
    }
}
