using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>Source-role scope, not a task authorization; shares validation with ordinary setup preview and v4 Native runtime.</summary>
public static class PreparedRoleSourceGrant
{
    public sealed record Fact(string Purpose,string Commit,string Path,int Line,int Bytes,string Sha);
    public sealed record Span(int Start,int End);
    public sealed record RoleSpan(int Start,int End,int ActionStart,int ActionEnd,Span[] DescriptionParts);
    public sealed record Manifest(Guid Owner,Guid Project,Guid Outline,Guid Chapter,string ChapterVersion,
        string ApprovalAuditRef,Fact[] Sources,int GoalEnd,string Title,RoleSpan[] Roles);
    public sealed record Trusted(Manifest Value,string Sha);
    public sealed record Pin(Guid SourceId,int Version,string Sha);
    public sealed record Item(Guid Id,int Version,Fact Source,string Content);
    public sealed record Projection(string Goal,string Plan,string Title,string IdentityJson,string[] Styles,Fact[] StyleFacts);
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static readonly JsonSerializerOptions Wire=new(JsonSerializerDefaults.Web){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    private static bool Hex(string? h,int n)=>h is not null&&h.Length==n&&h.All(char.IsAsciiHexDigitLower);
    private static string Sha(string text)=>Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text)));
    private static bool ValidFact(Fact f)=>f is not null&&(f.Purpose is "chapter_outline" or "style_rule")&&Hex(f.Commit,40)&&
      f.Path is {Length:>0 and <=512}&&!f.Path.StartsWith('/')&&!f.Path.Any(char.IsControl)&&f.Line>0&&f.Bytes is >0 and <=65536&&Hex(f.Sha,64);
    public static Trusted? ReadTrusted(Guid owner,Guid project,Guid outline,Guid chapter,string version)
    {
        var raw=Environment.GetEnvironmentVariable("PreparedRoleMaterials__ApprovedManifest");
        if(raw is not {Length:>0 and <=32000})return null;
        try {
            var a=JsonSerializer.Deserialize<Manifest>(raw,Wire);
            if(a is null||a.Owner!=owner||a.Project!=project||a.Outline!=outline||a.Chapter!=chapter||a.ChapterVersion!=version||
                !Hex(a.ApprovalAuditRef,64)||a.Sources is not {Length:4}||a.Sources.Any(x=>!ValidFact(x))||
                a.Sources.Count(x=>x.Purpose=="chapter_outline")!=1||a.Sources.Count(x=>x.Purpose=="style_rule")!=3||
                a.Sources.Select(x=>(x.Commit,x.Path,x.Line)).Distinct().Count()!=4||a.Roles is not {Length:3}||a.Title!="第1章"||a.GoalEnd<=0)
                return null;
            return new(a,Sha(raw));
        }catch(Exception e) when(e is JsonException or ArgumentException){return null;}
    }
    private static string Id(string sha,string prefix,int start,int end)=>prefix+"_"+Convert.ToHexStringLower(SHA256.HashData(
       Encoding.ASCII.GetBytes($"MuseSpace.NativeRoleSourceSpan.v1/{sha}/{prefix}/{start}/{end}")))[..32];
    public static Projection? Derive(Trusted trusted,Item[] items)
    {
        try{
            var a=trusted.Value;
            if(items.Length!=4||items.Select(x=>x.Id).Distinct().Count()!=4||a.Sources.Any(x=>items.Count(y=>y.Source==x)!=1)||
               items.Any(x=>x.Version!=1||x.Content.Any(c=>c is '\r' or '\n' or '\0')||Utf8.GetByteCount(x.Content)!=x.Source.Bytes||Sha(x.Content)!=x.Source.Sha)) return null;
            var source=items.Single(x=>x.Source.Purpose=="chapter_outline");
            var text=source.Content;
            if(a.GoalEnd>=text.Length)return null;
            string Slice(int x,int y)=>x>=0&&x<y&&y<=text.Length?text[x..y]:throw new ArgumentException("SPAN");
            var names=a.Roles.Select(r=>new ChapterCharacterIdentity(Slice(r.Start,r.End),[],[],true){Id=Id(source.Source.Sha,"r",r.Start,r.End)}).ToArray();
            var actions=a.Roles.Select((r,i)=>{
                _=Slice(r.ActionStart,r.ActionEnd);
                if(r.DescriptionParts is not {Length:>=1 and <=2})throw new ArgumentException("SPAN");
                return new ChapterIdentityRoleAction(Id(source.Source.Sha,"a",r.ActionStart,r.ActionEnd),names[i].Id!,
                    string.Concat(r.DescriptionParts.Select(s=>Slice(s.Start,s.End))),true);
            }).ToArray();
            var policy=new ChapterIdentityPolicy(2,names,[],[]){RoleActions=actions};
            if(!ChapterIdentityPolicy.Valid(policy))return null;
            var styles=items.Where(x=>x.Source.Purpose=="style_rule").OrderBy(x=>x.Source.Line).ToArray();
            return new(text[..a.GoalEnd],text[a.GoalEnd..],a.Title,ChapterIdentityPolicy.Serialize(policy),styles.Select(x=>x.Content).ToArray(),styles.Select(x=>x.Source).ToArray());
        }catch(Exception e) when(e is ArgumentException or InvalidOperationException or NullReferenceException){return null;}
    }
    public static bool MatchesChapter(Projection p,Chapter c)=>c.Number==1&&!c.IdentityPolicyStale&&c.Title==p.Title&&c.Goal==p.Goal&&c.Summary==p.Plan&&c.IdentityPolicyJson==p.IdentityJson;
    public static bool MatchesFields(Projection p,string? title,string? goal,string? plan,string? identity)=>title==p.Title&&goal==p.Goal&&plan==p.Plan&&identity==p.IdentityJson;
    public static string Digest(Trusted t,Guid grant,Pin[] pins,Projection p)=>Sha(JsonSerializer.Serialize(new{
        grant,t.Sha,t.Value.Owner,t.Value.Project,t.Value.Outline,t.Value.Chapter,t.Value.ChapterVersion,t.Value.ApprovalAuditRef,
        pins=pins.OrderBy(x=>x.SourceId).ToArray(),goal=Sha(p.Goal),plan=Sha(p.Plan),title=Sha(p.Title),identity=Sha(p.IdentityJson),
        styles=p.StyleFacts.Select(f=>f.Sha).ToArray(),roles="writer-four;semantic-judge-four-plus-current;blind-current-only;no-extra"},Wire));
    public static ChapterContract BuildWriterContract(Guid project,Guid outline,Guid chapter,Projection projection)
    {
        var policy=ChapterIdentityPolicy.Read(projection.IdentityJson)??throw new LocalDotHoldException();
        return new ChapterContract{ProjectId=project,OutlineId=outline,ChapterId=chapter,ChapterNumber=1,ChapterTitle=projection.Title,
            SceneGoal=projection.Goal,PlanSummary=projection.Plan,ApprovedStyleRules=projection.Styles.ToArray(),IdentityPolicy=policy,
            MustIncludePoints=policy.RequiredActions.Concat(policy.RequiredIdentityChecks()).Concat(policy.RequiredRoleActionChecks()).ToArray(),
            GenerationMode=GenerationMode.Original,ContinuitySourcePolicy=NativeFirstCaseApproval.Policy,SelectedPredecessors=[]};
    }
    public static string FormatStyles(string[] styles)=>styles is {Length:3}?
       "\n\n【作者明确批准的通用写法（非章纲情节）】\n"+string.Join("\n",styles):throw new LocalDotHoldException();

    private static NpgsqlCommand Cmd(NpgsqlConnection c,NpgsqlTransaction? t,string sql,params (string,object)[] args)
    {var cmd=new NpgsqlCommand(sql,c,t);foreach(var (n,v) in args)cmd.Parameters.AddWithValue(n,v);return cmd;}
    public static async Task<Item[]?> ReadItems(NpgsqlConnection c,NpgsqlTransaction? tx,Manifest m,Pin[]? pins,CancellationToken ct)
    {
        if(pins is not {Length:4}||pins.Any(x=>x is null||x.SourceId==Guid.Empty||x.Version!=1||!Hex(x.Sha,64))||pins.Select(x=>x.SourceId).Distinct().Count()!=4)return null;
        var items=new List<Item>();
        foreach(var p in pins){
            await using var cmd=Cmd(c,tx,"""
              SELECT id,version,purpose,repository_commit,repository_path,line_number,byte_length,sha,content
              FROM ms_role_sources WHERE id=@id AND version=@v AND sha=@sha AND owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch
              AND NOT EXISTS(SELECT 1 FROM ms_role_deactivations d WHERE d.source_id=ms_role_sources.id)
              """,("id",p.SourceId),("v",p.Version),("sha",p.Sha),("o",m.Owner),("p",m.Project),("ol",m.Outline),("ch",m.Chapter));
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct))return null;
            items.Add(new(r.GetGuid(0),r.GetInt32(1),new(r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt32(5),r.GetInt32(6),r.GetString(7)),r.GetString(8)));
        }
        return items.ToArray();
    }
    public static async Task<bool> IsMarkedAsync(MuseSpaceDbContext db,Guid project,CancellationToken ct)
    {
        var c=(NpgsqlConnection)db.Database.GetDbConnection();var open=c.State==ConnectionState.Open;
        if(!open)await c.OpenAsync(ct);
        try{
            await using var cmd=Cmd(c,null,"SELECT EXISTS(SELECT 1 FROM ms_prepared_role_targets WHERE project_id=@p)",("p",project));
            return (bool)(await cmd.ExecuteScalarAsync(ct))!;
        }finally{if(!open)await c.CloseAsync();}
    }
    public static async Task<Projection?> VerifyAsync(MuseSpaceDbContext db,Chapter chapter,Guid owner,Guid project,Guid outline,uint originalVersion,Guid grant,string expected,CancellationToken ct)
    {
        var trusted=ReadTrusted(owner,project,outline,chapter.Id,originalVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if(trusted is null||!Hex(expected,64))return null;
        var c=(NpgsqlConnection)db.Database.GetDbConnection();var open=c.State==ConnectionState.Open;
        if(!open)await c.OpenAsync(ct);
        try{
            string? raw=null;
            await using(var cmd=Cmd(c,null,"""
              SELECT g.pins::text FROM ms_prepared_role_grants g JOIN ms_prepared_role_targets t ON t.chapter_id=g.chapter_id
              WHERE g.id=@id AND g.owner_id=@o AND g.project_id=@p AND g.outline_id=@ol AND g.chapter_id=@ch AND g.chapter_version=@v
              AND g.approval_ref=@ref AND g.manifest_sha=@m AND g.grant_sha=@g
              AND t.owner_id=@o AND t.project_id=@p AND t.outline_id=@ol AND t.approval_ref=@ref
              """,("id",grant),("o",owner),("p",project),("ol",outline),("ch",chapter.Id),("v",trusted.Value.ChapterVersion),
              ("ref",trusted.Value.ApprovalAuditRef),("m",trusted.Sha),("g",expected)))
                raw=(string?)await cmd.ExecuteScalarAsync(ct);
            if(raw is null)return null;
            var pins=JsonSerializer.Deserialize<Pin[]>(raw,Wire);
            var items=await ReadItems(c,null,trusted.Value,pins,ct);
            var derived=items is null?null:Derive(trusted,items);
            return derived is not null&&MatchesChapter(derived,chapter)&&Digest(trusted,grant,pins!,derived)==expected?derived:null;
        }catch(JsonException){return null;}
        finally{if(!open)await c.CloseAsync();}
    }
}
