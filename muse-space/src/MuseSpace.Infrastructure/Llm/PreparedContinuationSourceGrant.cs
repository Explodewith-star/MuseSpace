using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;
using Fact=MuseSpace.Infrastructure.Llm.PreparedRoleSourceGrant.Fact;
using Item=MuseSpace.Infrastructure.Llm.PreparedRoleSourceGrant.Item;
using Pin=MuseSpace.Infrastructure.Llm.PreparedRoleSourceGrant.Pin;
using PriorPin=MuseSpace.Infrastructure.Llm.NativeFirstCaseApproval.PriorPin;
namespace MuseSpace.Infrastructure.Llm;

public static class PreparedContinuationSourceGrant
{
    public sealed record Slice(int Line,int Start,int End);
    public sealed record NewRole(Slice Name,bool Required);
    public sealed record RoleAction(string ActorId,Slice Evidence,Slice[] Description);
    public sealed record Manifest(Guid Owner,Guid Project,Guid Outline,Guid Chapter,int Number,string ChapterVersion,string ApprovalAuditRef,
        Fact[] Sources,Slice Title,Slice Goal,Slice Plan,string InheritedIdentitySha256,PriorPin[] Prior,
        string[] RequiredInheritedIds,NewRole[] NewRoles,RoleAction[] Actions,Slice[] RequiredActions);
    public sealed record Trusted(Manifest Value,string Sha);
    public sealed record Parent(PriorPin[] Pins,SelectedPredecessorPin[] ContractPins,string IdentityJson,string LatestFinal,string? LatestTitle);
    public sealed record Projection(int Number,string Title,string Goal,string Plan,string IdentityJson,string[] Styles,Fact[] StyleFacts,Parent Parent);
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static readonly JsonSerializerOptions Wire=PreparedRoleSourceGrant.Wire;
    private static string Sha(string s)=>Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(s)));
    private static bool Hex(string? s,int n)=>s is not null&&s.Length==n&&s.All(char.IsAsciiHexDigitLower);
    public static Trusted? ReadTrusted(Guid owner,Guid project,Guid outline,Guid chapter,int number,string version)
    {
        var raw=Environment.GetEnvironmentVariable("PreparedContinuationMaterials__ApprovedManifest");
        if(raw is not {Length:>0 and <=32000})return null;
        try {
            var a=JsonSerializer.Deserialize<Manifest>(raw,Wire);
            if(a is null||a.Owner!=owner||a.Project!=project||a.Outline!=outline||a.Chapter!=chapter||a.Number!=number||number is <2 or >8||
               a.ChapterVersion!=version||!Hex(a.ApprovalAuditRef,64)||!Hex(a.InheritedIdentitySha256,64)||
               a.Sources is null||a.Sources.Length!=(number==2?6:5)||a.Sources.Any(x=>x is null||
                 x.Purpose is not ("chapter_title" or "chapter_outline" or "style_rule")||!Hex(x.Commit,40)||x.Line<1||x.Bytes is <1 or >65536||!Hex(x.Sha,64)||
                 x.Path is not {Length:>0 and <=512}||x.Path.StartsWith('/')||x.Path.Any(char.IsControl))||
               a.Sources.Select(x=>x.Line).Distinct().Count()!=a.Sources.Length||a.Sources.Count(x=>x.Purpose=="chapter_title")!=1||
               a.Sources.Count(x=>x.Purpose=="chapter_outline")!=(number==2?2:1)||a.Sources.Count(x=>x.Purpose=="style_rule")!=3||
               a.Prior?.Length!=number-1||a.RequiredInheritedIds is null||a.NewRoles is null||a.Actions is null||a.RequiredActions is null||
               a.Title is null||a.Goal is null||a.Plan is null||a.RequiredInheritedIds.Distinct().Count()!=a.RequiredInheritedIds.Length||
               a.Prior.Where((p,i)=>p is null||p.Number!=i+1||p.TaskId!=p.ChapterId||p.TaskId==Guid.Empty||p.SelectionId==Guid.Empty||p.Version==0||!Hex(p.FinalSha256,64)||!Hex(p.SummarySha256,64)).Any())
                return null;
            return new(a,Sha(raw));
        }catch(Exception e) when(e is JsonException or ArgumentException){return null;}
    }
    public static async Task<Parent?> ReadParentAsync(MuseSpaceDbContext db,Guid owner,Guid project,Guid outline,Guid chapter,int number,CancellationToken ct)
    {
        if(number is <2 or >8)return null;
        var rows=await db.Chapters.AsNoTracking().Where(c=>c.StoryProjectId==project).OrderBy(c=>c.Number).ToArrayAsync(ct);
        if(rows.Length!=number||rows[^1].Id!=chapter||rows.Where((r,i)=>r.Number!=i+1||r.StoryOutlineId!=outline).Any()||
           !await NextChapterPlacement.VerifyRoleChildAsync(db,owner,project,outline,chapter,number,ct))return null;
        var pins=new List<PriorPin>();var contract=new List<SelectedPredecessorPin>();
        foreach(var p in rows.Take(number-1)){
            var selection=await StagedDerivedPublication.ReadRoleSelectionIdAsync(db,owner,project,outline,p.Id,ct);
            if(selection is null||p.LastDraftTaskId is not Guid task||p.Status!=ChapterStatus.Finalized||p.DraftText!=p.FinalText||
               p.FinalText is not {Length:>0} final||p.DraftSummary is not {Length:>0} summary||ChapterIdentityPolicy.Read(p.IdentityPolicyJson) is not {Version:2})return null;
            pins.Add(new(p.Id,task,selection.Value,p.Number,p.Version,Sha(final),Sha(summary)));
            contract.Add(new(p.Id,outline,p.Number,task,p.Version,ChapterStoryText.Fingerprint(final),ChapterStoryText.Fingerprint(summary)));
        }
        var last=rows[^2];
        return new(pins.ToArray(),contract.ToArray(),last.IdentityPolicyJson!,last.FinalText!,last.Title);
    }
    public static string InheritedPolicy(Parent p)
    {
        var old=ChapterIdentityPolicy.Read(p.IdentityJson)??throw new LocalDotHoldException();
        return ChapterIdentityPolicy.Serialize(new(2,old.Characters.Select(c=>c with{Required=false}).ToArray(),[],[]){RoleActions=[]});
    }
    public static Projection? Derive(Trusted t,Item[] items,Parent parent)
    {
        try{
            var a=t.Value;var old=ChapterIdentityPolicy.Read(parent.IdentityJson);
            if(old is not {Version:2}||Sha(parent.IdentityJson)!=a.InheritedIdentitySha256||!parent.Pins.SequenceEqual(a.Prior)||
               parent.ContractPins.Length!=a.Number-1||parent.LatestFinal is not {Length:>0}||Sha(parent.LatestFinal)!=a.Prior[^1].FinalSha256||
               items.Length!=a.Sources.Length||items.Select(x=>x.Id).Distinct().Count()!=items.Length||a.Sources.Any(x=>items.Count(y=>y.Source==x)!=1)||
               items.Any(x=>x.Version!=1||x.Content.Any(c=>c is '\r' or '\n' or '\0')||Utf8.GetByteCount(x.Content)!=x.Source.Bytes||Sha(x.Content)!=x.Source.Sha))return null;
            Item Source(Slice s,string purpose)=>items.Single(x=>x.Source.Line==s.Line&&x.Source.Purpose==purpose);
            string SliceText(Slice s,string purpose){
                var item=Source(s,purpose);return s.Start>=0&&s.End>s.Start&&s.End<=item.Content.Length?item.Content[s.Start..s.End]:throw new ArgumentException("SPAN");
            }
            string Id(Slice s,string kind){var source=Source(s,"chapter_outline");return kind+"_"+Sha($"MuseSpace.NativeRoleSourceSpan.v1/{source.Source.Sha}/{kind}/{s.Start}/{s.End}")[..32];}
            if(a.RequiredInheritedIds.Any(id=>!old.Characters.Any(c=>c.Id==id)))return null;
            var names=old.Characters.Select(c=>c with{Required=a.RequiredInheritedIds.Contains(c.Id)}).Concat(a.NewRoles.Select(r=>new ChapterCharacterIdentity(
                SliceText(r.Name,"chapter_outline"),[],[],r.Required){Id=Id(r.Name,"r")})).ToArray();
            var actions=a.Actions.Select(r=>{
                _=SliceText(r.Evidence,"chapter_outline");
                if(r.Description is not {Length:>=1 and <=2})throw new ArgumentException("SPAN");
                return new ChapterIdentityRoleAction(Id(r.Evidence,"a"),r.ActorId,string.Concat(r.Description.Select(s=>SliceText(s,"chapter_outline"))),true);
            }).ToArray();
            var required=a.RequiredActions.Select(s=>SliceText(s,"chapter_outline")).ToArray();
            var policy=new ChapterIdentityPolicy(2,names,required,[]){RoleActions=actions};
            if(!ChapterIdentityPolicy.Valid(policy))return null;
            var styles=items.Where(x=>x.Source.Purpose=="style_rule").OrderBy(x=>x.Source.Line).ToArray();
            return new(a.Number,SliceText(a.Title,"chapter_title"),SliceText(a.Goal,"chapter_outline"),SliceText(a.Plan,"chapter_outline"),
                ChapterIdentityPolicy.Serialize(policy),styles.Select(x=>x.Content).ToArray(),styles.Select(x=>x.Source).ToArray(),parent);
        }catch(Exception e) when(e is ArgumentException or InvalidOperationException or NullReferenceException){return null;}
    }
    public static bool MatchesFields(Projection p,string? title,string? goal,string? plan,string? identity)=>title==p.Title&&goal==p.Goal&&plan==p.Plan&&identity==p.IdentityJson;
    public static string Digest(Trusted t,Guid grant,Pin[] pins,Projection p)=>Sha(JsonSerializer.Serialize(new{
        grant,t.Sha,t.Value.Owner,t.Value.Project,t.Value.Outline,t.Value.Chapter,t.Value.Number,t.Value.ChapterVersion,t.Value.ApprovalAuditRef,
        prior=t.Value.Prior,pins=pins.OrderBy(x=>x.SourceId).ToArray(),goal=Sha(p.Goal),plan=Sha(p.Plan),title=Sha(p.Title),identity=Sha(p.IdentityJson),
        styles=p.StyleFacts.Select(f=>f.Sha).ToArray(),roles="writer-current-and-selected-prior;semantic-judge-current-plus-own-draft;selected-evidence-current-and-selected-prior;blind-current-only;no-extra"},Wire));
    public static ChapterContract BuildWriterContract(Guid project,Guid outline,Guid chapter,Projection p)
    {
        var policy=ChapterIdentityPolicy.Read(p.IdentityJson)??throw new LocalDotHoldException();
        return new ChapterContract{ProjectId=project,OutlineId=outline,ChapterId=chapter,ChapterNumber=p.Number,ChapterTitle=p.Title,
            SceneGoal=p.Goal,PlanSummary=p.Plan,ApprovedStyleRules=p.Styles.ToArray(),IdentityPolicy=policy,
            MustIncludePoints=policy.RequiredActions.Concat(policy.RequiredIdentityChecks()).Concat(policy.RequiredRoleActionChecks()).ToArray(),
            GenerationMode=GenerationMode.Original,ContinuitySourcePolicy=NativeFirstCaseApproval.Policy,
            SelectedPredecessors=p.Parent.ContractPins.ToArray(),ContinuationSource=new(p.Parent.ContractPins[^1].ChapterId,outline,p.Number-1,p.Parent.LatestTitle,true,p.Parent.ContractPins[^1].FinalSha256)};
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection c,NpgsqlTransaction? t,string sql,params (string,object)[] args)
    {var cmd=new NpgsqlCommand(sql,c,t);foreach(var (n,v) in args)cmd.Parameters.AddWithValue(n,v);return cmd;}
    public static async Task<Item[]?> ReadItems(NpgsqlConnection c,NpgsqlTransaction? t,Manifest m,Pin[]? pins,CancellationToken ct)
    {
        if(pins is null||pins.Length!=m.Sources.Length||pins.Any(x=>x is null||x.SourceId==Guid.Empty||x.Version!=1||!Hex(x.Sha,64))||pins.Select(x=>x.SourceId).Distinct().Count()!=pins.Length)return null;
        var items=new List<Item>();
        foreach(var p in pins){
            await using var cmd=Cmd(c,t,"""
              SELECT id,version,purpose,repository_commit,repository_path,line_number,byte_length,sha,content
              FROM ms_continuation_sources WHERE id=@id AND version=@v AND sha=@sha AND owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch
                AND NOT EXISTS(SELECT 1 FROM ms_continuation_deactivations d WHERE d.source_id=ms_continuation_sources.id)
              """,("id",p.SourceId),("v",p.Version),("sha",p.Sha),("o",m.Owner),("p",m.Project),("ol",m.Outline),("ch",m.Chapter));
            await using var r=await cmd.ExecuteReaderAsync(ct);if(!await r.ReadAsync(ct))return null;
            items.Add(new(r.GetGuid(0),r.GetInt32(1),new(r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt32(5),r.GetInt32(6),r.GetString(7)),r.GetString(8)));
        }
        return items.ToArray();
    }
    public static async Task<Projection?> VerifyAsync(MuseSpaceDbContext db,Chapter chapter,Guid owner,Guid project,Guid outline,
        uint originalVersion,Guid grant,string expected,string approvalRef,PriorPin[] prior,CancellationToken ct)
    {
        var trusted=ReadTrusted(owner,project,outline,chapter.Id,chapter.Number,originalVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if(trusted is null||trusted.Value.ApprovalAuditRef!=approvalRef||!trusted.Value.Prior.SequenceEqual(prior)||!Hex(expected,64)||chapter.IdentityPolicyStale)return null;
        var parent=await ReadParentAsync(db,owner,project,outline,chapter.Id,chapter.Number,ct);
        if(parent is null)return null;
        var c=(NpgsqlConnection)db.Database.GetDbConnection();var open=c.State==ConnectionState.Open;if(!open)await c.OpenAsync(ct);
        try{
            string? raw;
            await using(var cmd=Cmd(c,null,"""
              SELECT g.pins::text FROM ms_continuation_grants g JOIN ms_continuation_targets t ON t.chapter_id=g.chapter_id
              WHERE g.id=@id AND g.owner_id=@o AND g.project_id=@p AND g.outline_id=@ol AND g.chapter_id=@ch AND g.chapter_version=@v
               AND g.approval_ref=@ref AND g.manifest_sha=@m AND g.grant_sha=@g
               AND t.owner_id=@o AND t.project_id=@p AND t.outline_id=@ol AND t.chapter_number=@number AND t.approval_ref=@ref
              """,("id",grant),("o",owner),("p",project),("ol",outline),("ch",chapter.Id),("v",trusted.Value.ChapterVersion),
              ("ref",approvalRef),("m",trusted.Sha),("g",expected),("number",chapter.Number)))
                raw=(string?)await cmd.ExecuteScalarAsync(ct);
            if(raw is null)return null;
            var pins=JsonSerializer.Deserialize<Pin[]>(raw,Wire);var items=await ReadItems(c,null,trusted.Value,pins,ct);
            var derived=items is null?null:Derive(trusted,items,parent);
            return derived is not null&&MatchesFields(derived,chapter.Title,chapter.Goal,chapter.Summary,chapter.IdentityPolicyJson)&&Digest(trusted,grant,pins!,derived)==expected?derived:null;
        }catch(JsonException){return null;}finally{if(!open)await c.CloseAsync();}
    }
}
