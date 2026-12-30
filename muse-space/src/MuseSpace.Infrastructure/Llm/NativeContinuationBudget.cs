using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Llm;

public sealed partial class NativeFirstCaseApproval
{
    public sealed record ContinuationLink(int Version,Guid RunId,Guid OwnerId,Guid ProjectId,Guid BranchId,Guid OutlineId,
        Guid ChapterId,int ChapterNumber,uint ChapterVersion,Guid RequestId,Guid TaskId,
        string RunPinSha256,string? PreviousLinkSha256,PriorPin PreviousSelection,string PreviousAdmissionSha256,
        string PreviousReceiptSetSha256,Guid SourceGrantId,string SourceGrantSha256,string WriterOfferSha256Expected,
        string ApprovalAuditRef,DateTimeOffset ExpiresUtc,int MaxPhaseCalls);

    public bool MatchesContinuationWriterOffer(string sha)=>ContinuationBound&&Sha(sha)&&ReadContinuationChain(ProofRoot(),Binding,Value).WriterOfferSha256Expected==sha;
    public async Task<bool> VerifyContinuationPreflightAsync(Chapter c,IPromptTemplateProvider templates,IPromptTemplateRenderer renderer,ITokenCounter tokens,CancellationToken ct)
    {
        if(!ContinuationBound)return true;
        _continuationPreflightVerified=false;
        if(_continuationProjection is not { } p)return false;
        var evidence=await PromptCompileStep.PreviewPreparedContinuationWriterAsync(WriterContract(c),p.Parent.LatestFinal,templates,renderer,tokens,ct);
        _continuationPreflightVerified=evidence.FitsBudget&&MatchesContinuationWriterOffer(evidence.OfferPayloadSha256);
        return _continuationPreflightVerified;
    }
    public static async Task<bool> VerifyRetainedContinuationSelectionsAsync(MuseSpaceDbContext db,Guid task,Guid owner,Guid project,Guid outline,int number,
      SelectedPredecessorPin[] pins,bool currentAdoption,CancellationToken ct)
    {
        var admission=ReadRetainedAdmission(task);
        if(admission?.ContinuationLinkSha256 is null)return true; // existing lanes still enforce their original budget and selected guards.
        try{
            if(Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS") is not {Length:>0} root||pins.Length!=number-1)return false;
            LocalDotPhases.VerifyPrivateDirectory(root);_=ReadContinuationChain(root,admission,null);
            if(currentAdoption){
                if(!Directory.EnumerateFiles(root,"native-continuation-*.json").ToHashSet(StringComparer.Ordinal).SetEquals(Enumerable.Range(2,number-1).Select(n=>ContinuationFile(root,n)))||
                   Directory.EnumerateFiles(root,"native-chapter-*.slot").Count()!=number||
                   Directory.EnumerateFiles(root,"native-phase-*.slot").Count()!=ContinuationCap(number)||
                   Directory.EnumerateFiles(root,"*.native-reserved.json").Count()!=ContinuationCap(number))return false;
            }
            for(var i=0;i<pins.Length;i++){
                var p=pins[i];var selection=ReadContinuationLink(root,i+2).Value.PreviousSelection;
                if(selection.ChapterId!=p.ChapterId||selection.TaskId!=p.TaskId||selection.Number!=p.Number||selection.Version!=p.Version||
                   !string.Equals(selection.FinalSha256,p.FinalSha256,StringComparison.OrdinalIgnoreCase)||!string.Equals(selection.SummarySha256,p.SummarySha256,StringComparison.OrdinalIgnoreCase))return false;
                var id=await StagedDerivedPublication.ReadRoleSelectionIdAsync(db,owner,project,outline,p.ChapterId,ct);
                if(id!=selection.SelectionId)return false;
            }
            return true;
        }catch(Exception e) when(e is LocalDotHoldException or IOException or UnauthorizedAccessException or JsonException or ArgumentException){return false;}
    }
    private static int ContinuationCap(int number)
    { Need(number is >=1 and <=8);return 6+7*(number-1); }
    private static string ContinuationFile(string root,int number)=>Path.Combine(root,$"native-continuation-{number}.json");
    private static bool ExactContinuationKeys(JsonElement item,params string[] names)
    {
        if(item.ValueKind!=JsonValueKind.Object)return false;
        var keys=new HashSet<string>(StringComparer.Ordinal);
        return item.EnumerateObject().All(x=>keys.Add(x.Name))&&keys.SetEquals(names);
    }
    private static (ContinuationLink Value,string Sha) ReadContinuationLink(string root,int number)
    {
        var raw=LocalDotPhases.ReadExactBytes(ContinuationFile(root,number),16000);
        using var doc=JsonDocument.Parse(raw);var el=doc.RootElement;
        Need(ExactContinuationKeys(el,"version","runId","ownerId","projectId","branchId","outlineId","chapterId",
          "chapterNumber","chapterVersion","requestId","taskId","runPinSha256","previousLinkSha256","previousSelection",
          "previousAdmissionSha256","previousReceiptSetSha256","sourceGrantId","sourceGrantSha256","writerOfferSha256Expected","approvalAuditRef","expiresUtc","maxPhaseCalls"));
        Need(ExactContinuationKeys(el.GetProperty("previousSelection"),"chapterId","taskId","selectionId","number","version","finalSha256","summarySha256"));
        var l=JsonSerializer.Deserialize<ContinuationLink>(raw,Wire)??throw new LocalDotHoldException();
        Need(l.Version==1&&l.ChapterNumber==number&&l.ChapterVersion>0&&l.TaskId==l.ChapterId&&l.TaskId!=Guid.Empty&&l.RequestId!=Guid.Empty&&
             l.SourceGrantId!=Guid.Empty&&Sha(l.RunPinSha256)&&Sha(l.PreviousAdmissionSha256)&&Sha(l.PreviousReceiptSetSha256)&&Sha(l.SourceGrantSha256)&&
             Sha(l.WriterOfferSha256Expected)&&Sha(l.ApprovalAuditRef)&&l.ExpiresUtc!=default&&
             l.MaxPhaseCalls==ContinuationCap(number)&&
             (number==2?l.PreviousLinkSha256 is null:Sha(l.PreviousLinkSha256))&&
             l.PreviousSelection is { } p&&p.Number==number-1&&p.ChapterId!=Guid.Empty&&p.TaskId==p.ChapterId&&p.SelectionId!=Guid.Empty&&
             p.Version>0&&Sha(p.FinalSha256)&&Sha(p.SummarySha256));
        return (l,Hash(raw));
    }
    // Fixed ordered receipt-set digest includes exact persisted slot, reservation and consumed bytes, never prose.
    private static string ReceiptSetSha(string root, Admission a)
    {
        var tickets=new HashSet<Guid>();
        var rows=new List<object>();
        var phases=LocalDotPhases.SequenceFor(a.ChapterNumber);
        for(var i=0;i<phases.Length;i++){
            var phase=phases[i];var ordinal=(a.ChapterNumber==1?0:6+7*(a.ChapterNumber-2))+i+1;
            var slot=Path.Combine(root,$"native-phase-{ordinal}.slot");var reservation=PhaseFile(root,a.TaskId,phase);
            var consumed=Path.Combine(root,a.TaskId.ToString("D")+"."+phase+".consumed");
            var slotBytes=LocalDotPhases.ReadExactBytes(slot,8192);
            var reserveBytes=LocalDotPhases.ReadExactBytes(reservation,8192);
            var r=JsonSerializer.Deserialize<Reservation>(reserveBytes,Wire)??throw new LocalDotHoldException();
            Need(r==JsonSerializer.Deserialize<Reservation>(slotBytes,Wire)&&r.RunId==a.RunId&&r.TaskId==a.TaskId&&r.Phase==phase&&
                r.ApprovalSha256==a.ApprovalSha256&&r.Ticket!=Guid.Empty&&tickets.Add(r.Ticket)&&Sha(r.PromptSha256));
            ValidateConsumption(root,a,r,1);
            rows.Add(new{phase,ordinal,slotSha256=Hash(slotBytes),reservationSha256=Hash(reserveBytes),consumedSha256=Hash(LocalDotPhases.ReadExactBytes(consumed,8192))});
        }
        return Hash(JsonSerializer.SerializeToUtf8Bytes(rows,Wire));
    }
    // Trust derives from configured manifest pin + immutable previous history, not arbitrary link fields. No link publisher here.
    private static ContinuationLink ReadContinuationChain(string root,Admission current,Manifest? manifest)
    {
        Need(current.ChapterNumber is >=2 and <=8&&current.RoleProtocol&&Sha(current.ContinuationLinkSha256)&&
             current.MaxRunPhaseCalls==ContinuationCap(current.ChapterNumber));
        var runRaw=LocalDotPhases.ReadExactBytes(Path.Combine(root,"native-run.json"),8192);
        var run=JsonSerializer.Deserialize<RunPin>(runRaw,Wire);
        Need(run==new RunPin(current.RunId,current.OwnerId,current.ProjectId,current.BranchId,current.OutlineId,6,root,true));
        var runSha=Hash(runRaw);
        string? previousLinkSha=null;
        ContinuationLink? last=null;
        var chapterIds=new HashSet<Guid>();var requests=new HashSet<Guid>();var approvalRefs=new HashSet<string>(StringComparer.Ordinal);var grantIds=new HashSet<Guid>();
        for(var n=1;n<=current.ChapterNumber;n++){
            byte[]? admissionRaw=null;
            Admission a;
            if(n==current.ChapterNumber)a=current;
            else {
                admissionRaw=LocalDotPhases.ReadExactBytes(Path.Combine(root,$"native-chapter-{n}.slot"),8192);
                a=JsonSerializer.Deserialize<Admission>(admissionRaw,Wire)??throw new LocalDotHoldException();
                Need(admissionRaw.SequenceEqual(LocalDotPhases.ReadExactBytes(AdmissionFile(root,a.TaskId),8192)));
            }
            Need(a.RunId==current.RunId&&a.OwnerId==current.OwnerId&&a.ProjectId==current.ProjectId&&a.BranchId==current.BranchId&&a.OutlineId==current.OutlineId&&
               a.ChapterNumber==n&&a.TaskId==a.ChapterId&&a.TaskId!=Guid.Empty&&a.RequestId!=Guid.Empty&&a.ChapterVersion>0&&
               a.PhaseBudget==LocalDotPhases.SequenceFor(n).Length&&a.RoleProtocol&&a.MaxRunPhaseCalls==ContinuationCap(n)&&
               chapterIds.Add(a.ChapterId)&&requests.Add(a.RequestId)&&Sha(a.ApprovalSha256));
            if(n==1){Need(a.ContinuationLinkSha256 is null);continue;}
            var (link,linkSha)=ReadContinuationLink(root,n);
            Need(linkSha==a.ContinuationLinkSha256&&link.RunId==a.RunId&&link.OwnerId==a.OwnerId&&link.ProjectId==a.ProjectId&&
                link.BranchId==a.BranchId&&link.OutlineId==a.OutlineId&&link.ChapterId==a.ChapterId&&link.ChapterVersion==a.ChapterVersion&&
                link.RequestId==a.RequestId&&link.TaskId==a.TaskId&&link.RunPinSha256==runSha&&link.PreviousLinkSha256==previousLinkSha&&
                approvalRefs.Add(link.ApprovalAuditRef)&&grantIds.Add(link.SourceGrantId));
            var parentRaw=LocalDotPhases.ReadExactBytes(Path.Combine(root,$"native-chapter-{n-1}.slot"),8192);
            var parent=JsonSerializer.Deserialize<Admission>(parentRaw,Wire)??throw new LocalDotHoldException();
            Need(link.PreviousAdmissionSha256==Hash(parentRaw)&&link.PreviousSelection.ChapterId==parent.ChapterId&&link.PreviousSelection.TaskId==parent.TaskId&&
                link.PreviousReceiptSetSha256==ReceiptSetSha(root,parent));
            if(manifest is not null)Need(link.PreviousSelection==manifest.Prior[n-2]);
            if(n<current.ChapterNumber){
                var first=LocalDotPhases.Read<Reservation>(PhaseFile(root,a.TaskId,LocalDotPhases.SequenceFor(n)[0]),8192);
                Need(first is not null&&first.PromptSha256==link.WriterOfferSha256Expected);
            }
            previousLinkSha=linkSha;last=link;
        }
        Need(last is not null);
        if(manifest is not null)Need(last!.SourceGrantId==manifest.SourceGrantId&&last.SourceGrantSha256==manifest.SourceGrantSha256&&
            last.ExpiresUtc==manifest.ExpiresUtc&&last.ExpiresUtc>DateTimeOffset.UtcNow);
        return last!;
    }
}
