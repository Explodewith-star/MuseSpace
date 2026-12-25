using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MuseSpace.Api.Controllers;

[ApiController, Authorize(Roles="User"), ProjectAccess]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/role-materials-v1")]
public sealed class OrdinaryRoleMaterialsController(MuseSpaceDbContext db, IConfiguration cfg, IWebHostEnvironment host) : ControllerBase
{
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record AddSource(string? Purpose,string? Commit,string? Path,int Line,string? Content,string? ExpectedChapterVersion);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record DeactivateSource(Guid SourceId,int Version,string? ExpectedChapterVersion);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record SourcePin(Guid SourceId,int Version,string? Sha);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record AuthorGrant(string? ExpectedChapterVersion,SourcePin[]? Sources);
    public sealed record ApprovedSource(string Purpose,string Commit,string Path,int Line,int Bytes,string Sha);
    public sealed record ApprovedManifest(Guid Owner,Guid Project,Guid Chapter,string ChapterVersion,string ApprovalAuditRef,ApprovedSource[] Sources);
    private sealed record Scope(Guid Owner, Guid Project, Guid Outline, Guid Chapter, int Number,string Version);
    private sealed class Rejected(string message,int status=409):Exception(message) { public int Status=>status; }
    private static readonly Guid Nil=Guid.Empty;
    private static readonly UTF8Encoding Utf8=new(false,true);

    private NpgsqlCommand Cmd(NpgsqlConnection c,NpgsqlTransaction t,string sql, params (string Name,object? Value)[] args)
    {
        var cmd=new NpgsqlCommand(sql,c,t);
        foreach(var (name,value) in args)
            if(value is null) cmd.Parameters.Add(new NpgsqlParameter(name,NpgsqlDbType.Uuid){Value=DBNull.Value});
            else cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }
    private async Task<object?> Scalar(NpgsqlConnection c,NpgsqlTransaction t,string sql,CancellationToken ct,params (string,object?)[] a)
    {await using var cmd=Cmd(c,t,sql,a);return await cmd.ExecuteScalarAsync(ct);}
    private async Task<int> Exec(NpgsqlConnection c,NpgsqlTransaction t,string sql,CancellationToken ct,params (string,object?)[] a)
    {await using var cmd=Cmd(c,t,sql,a);return await cmd.ExecuteNonQueryAsync(ct);}
    private static void Require(bool yes,string msg,int status=409) { if(!yes)throw new Rejected(msg,status); }

    // Lock order: project -> outline rows -> all chapter rows. Every manual operation uses the same
    // project row mutex even when the target is a different chapter, preventing write skew across ancestors.
    // Original generation/adoption services are not changed and manual records are never consumed by them.
    private async Task<Scope> ScopeAsync(NpgsqlConnection c,NpgsqlTransaction t,Guid owner,Guid p,Guid ch,CancellationToken ct)
    {
        Require((bool?)await Scalar(c,t,"""SELECT true FROM story_projects WHERE "Id"=@p AND "UserId"=@o AND "OutlineType"='原创主线' FOR UPDATE""",ct,("p",p),("o",owner))==true,"SCOPE_NOT_FOUND",404);
        var prepared=NativeFirstCaseApproval.PreparedIds(p);
        // All outlines in this project are locked; do not admit any prepared or source-based project.
        await using(var lockO=Cmd(c,t,"""SELECT "Id" FROM story_outlines WHERE "StoryProjectId"=@p ORDER BY "Id" FOR UPDATE""",("p",p)))
        await using(var reader=await lockO.ExecuteReaderAsync(ct))
            while(await reader.ReadAsync(ct)) {}
        await using(var lockC=Cmd(c,t,"""SELECT "Id" FROM chapters WHERE "StoryProjectId"=@p ORDER BY "Id" FOR UPDATE""",("p",p)))
        await using(var reader=await lockC.ExecuteReaderAsync(ct))
            while(await reader.ReadAsync(ct)) {}
        Require((bool?)await Scalar(c,t,"""
            SELECT NOT EXISTS(SELECT 1 FROM story_outlines WHERE "StoryProjectId"=@p AND
                ("Id"=@prepared OR "ChainId"=@branch OR "Mode"<>0 OR "SourceNovelId" IS NOT NULL OR "PreviousOutlineId" IS NOT NULL
                  OR "SourceRangeStart" IS NOT NULL OR "SourceRangeEnd" IS NOT NULL OR "BranchTopic" IS NOT NULL OR "ContinuationAnchor" IS NOT NULL))
             AND NOT EXISTS(SELECT 1 FROM chapters WHERE "StoryProjectId"=@p AND
               ("IdentityPolicyJson" IS NOT NULL OR "IdentityPolicyStale" OR "Status"<>0 OR "DraftText" IS NOT NULL
                OR "FinalText" IS NOT NULL OR "DraftSummary" IS NOT NULL OR "LastDraftTaskId" IS NOT NULL OR "ContractSnapshot" IS NOT NULL))
             AND NOT EXISTS(SELECT 1 FROM background_tasks WHERE "StoryProjectId"=@p)
            """,ct,("p",p),("prepared",prepared.Outline),("branch",prepared.Branch))==true,"PROJECT_NOT_ORDINARY",404);
        await using var cmd=Cmd(c,t,"""
            SELECT c."StoryOutlineId",c."Number",c.xmin::text FROM chapters c JOIN story_outlines o ON o."Id"=c."StoryOutlineId"
             WHERE c."Id"=@ch AND c."StoryProjectId"=@p AND o."StoryProjectId"=@p
            """,("p",p),("ch",ch));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        Require(await r.ReadAsync(ct),"SCOPE_NOT_FOUND",404);
        return new(owner,p,r.GetGuid(0),ch,r.GetInt32(1),r.GetString(2));
    }
    private async Task<ActionResult<ApiResponse<JsonElement?>>> Run(Guid p,Guid ch,
        Func<NpgsqlConnection,NpgsqlTransaction,Scope,Task<JsonElement>> work,CancellationToken ct)
    {
        Response.Headers.CacheControl="no-store";
        if(!cfg.GetValue<bool>("OrdinaryRoleMaterials:Enabled")||host.IsEnvironment("DotCloudPrivate")||
            NativeFirstCaseApproval.IsConfigured||LocalDotPhases.Enabled||LocalIdentityPolicyPin.RoleLifecycleRequested)
            return NotFound(ApiResponse<JsonElement?>.Fail("ROLE_MATERIALS_DISABLED"));
        if(!ProjectRequesterIdentity.TryRead(User,out var uid)||uid is not Guid o)
            return Unauthorized(ApiResponse<JsonElement?>.Fail("USER_REQUIRED"));
        if(Request.Query.Count!=0) return BadRequest(ApiResponse<JsonElement?>.Fail("INVALID_QUERY"));
        await db.Database.OpenConnectionAsync(ct);
        var c=(NpgsqlConnection)db.Database.GetDbConnection();
        await using var t=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        try {
            await Exec(c,t,"SET LOCAL lock_timeout='5s'; SET LOCAL statement_timeout='15s'",ct);
            var sc=await ScopeAsync(c,t,o,p,ch,ct);
            var result=await work(c,t,sc);
            await t.CommitAsync(ct);
            return Ok(ApiResponse<JsonElement?>.Ok(result));
        } catch(Rejected e) {
            await t.RollbackAsync(CancellationToken.None);
            return StatusCode(e.Status,ApiResponse<JsonElement?>.Fail(e.Message));
        } catch(PostgresException) {
            await t.RollbackAsync(CancellationToken.None);
            return Conflict(ApiResponse<JsonElement?>.Fail("TRANSACTION_REJECTED"));
        }
    }
    private static JsonElement Json(object o)=>JsonSerializer.SerializeToElement(o,new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web) {
        UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
    private ApprovedManifest? Approval(Scope s) {
        var raw=cfg["OrdinaryRoleMaterials:ApprovedManifest"];
        if(string.IsNullOrEmpty(raw)) return null;
        try {
            var a=JsonSerializer.Deserialize<ApprovedManifest>(raw,Strict);
            if(a is null || a.Owner!=s.Owner || a.Project!=s.Project || a.Chapter!=s.Chapter || a.ChapterVersion!=s.Version ||
               a.Sources is not {Length:4} || !Hex(a.ApprovalAuditRef,64) ||
               a.Sources.Any(x=>x is null||!Fact(x.Purpose,x.Commit,x.Path,x.Line,x.Bytes,x.Sha)) ||
               a.Sources.Count(x=>x.Purpose=="chapter_outline")!=1 ||
               a.Sources.Count(x=>x.Purpose=="style_rule")!=3 ||
               a.Sources.Select(x=>(x.Commit,x.Path,x.Line)).Distinct().Count()!=4) return null;
            return a;
        }catch(JsonException){return null;}
    }
    private static bool Hex(string? str,int n)=>str is not null&&str.Length==n&&str.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Fact(string? purpose,string? commit,string? path,int line,int bytes,string? sha)=>
        purpose is "chapter_outline" or "style_rule" && Hex(commit,40) && path is {Length:>0 and <=512} &&
        !path.StartsWith('/') && !path.Contains('\\') && !path.Split('/').Any(x=>x is "" or "." or "..") &&
        !path.Any(char.IsControl) && line>0 && bytes is >0 and <=65536 && Hex(sha,64);
    private static void Version(Scope s,string? expected)=>Require(expected==s.Version,"CHAPTER_VERSION_STALE");
    [HttpPost("sources"),RequestSizeLimit(400000),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Add(Guid projectId,Guid chapterId,AddSource input,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Version(s,input.ExpectedChapterVersion);
            byte[] bytes;
            try{bytes=Utf8.GetBytes(input.Content??"");}catch(EncoderFallbackException){throw new Rejected("INVALID_CONTENT",400);}
            var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
            Require(Fact(input.Purpose,input.Commit,input.Path,input.Line,bytes.Length,hash)&&
                !input.Content!.Contains('\n')&&!input.Content.Contains('\r')&&!input.Content.Contains('\0'),"INVALID_SOURCE",400);
            Require((long)(await Scalar(c,t,"SELECT count(*) FROM ms_role_sources WHERE chapter_id=@ch",ct,("ch",s.Chapter)))!<200,"SOURCE_LIMIT");
            var id=Guid.NewGuid();
            await Exec(c,t,"""
                INSERT INTO ms_role_sources(id,owner_id,project_id,outline_id,chapter_id,version,purpose,repository_commit,repository_path,line_number,content,byte_length,sha)
                VALUES(@id,@o,@p,@ol,@ch,1,@purpose,@commit,@path,@line,@content,@bytes,@sha)
                """,ct,("id",id),("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter),("purpose",input.Purpose),("commit",input.Commit),("path",input.Path),("line",input.Line),("content",input.Content),("bytes",bytes.Length),("sha",hash));
            return Json(new {id,version=1,sha=hash,bytes=bytes.Length});
        },ct);
    [HttpPost("deactivate"),RequestSizeLimit(8192),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Deactivate(Guid projectId,Guid chapterId,DeactivateSource input,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Version(s,input.ExpectedChapterVersion);
            Require(await Exec(c,t,"""
                INSERT INTO ms_role_deactivations(source_id)
                SELECT id FROM ms_role_sources WHERE id=@id AND chapter_id=@ch AND owner_id=@o AND project_id=@p AND outline_id=@ol AND version=@v
                  AND NOT EXISTS(SELECT 1 FROM ms_role_deactivations d WHERE d.source_id=ms_role_sources.id)
                """,ct,("id",input.SourceId),("ch",s.Chapter),("o",s.Owner),("p",s.Project),("ol",s.Outline),("v",input.Version))==1,"SOURCE_NOT_ACTIVE");
            return Json(new {id=input.SourceId,deactivated=true});
        },ct);
    private sealed record Metadata(Guid Id,int Version,string Purpose,string Commit,string Path,int Line,int Bytes,string Sha);
    private async Task<Metadata?> ReadPin(NpgsqlConnection c,NpgsqlTransaction t,Scope s,SourcePin pin,CancellationToken ct){
        await using var cmd=Cmd(c,t,"""
            SELECT id,version,purpose,repository_commit,repository_path,line_number,byte_length,sha,content
            FROM ms_role_sources WHERE id=@id AND version=@v AND sha=@sha AND owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch
             AND NOT EXISTS(SELECT 1 FROM ms_role_deactivations d WHERE d.source_id=ms_role_sources.id)
            """,("id",pin.SourceId),("v",pin.Version),("sha",pin.Sha),("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return null;
        var bytes=Utf8.GetBytes(r.GetString(8));
        if(bytes.Length!=r.GetInt32(6)||Convert.ToHexStringLower(SHA256.HashData(bytes))!=r.GetString(7))return null;
        return new(r.GetGuid(0),r.GetInt32(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt32(5),r.GetInt32(6),r.GetString(7));
    }
    private static bool Matches(Metadata x,ApprovedSource a)=>x.Purpose==a.Purpose&&x.Commit==a.Commit&&x.Path==a.Path&&x.Line==a.Line&&x.Bytes==a.Bytes&&x.Sha==a.Sha;
    private async Task<Metadata[]?> ValidatePins(NpgsqlConnection c,NpgsqlTransaction t,Scope s,SourcePin[]? pins,ApprovedManifest? a,CancellationToken ct){
        if(a is null||pins is not {Length:4}||pins.Any(x=>x is null||x.SourceId==Nil||x.Version<1||!Hex(x.Sha,64))||pins.Select(x=>x.SourceId).Distinct().Count()!=4)return null;
        var items=new List<Metadata>();
        foreach(var pin in pins){var item=await ReadPin(c,t,s,pin,ct);if(item is null)return null;items.Add(item);}
        if(a.Sources.Any(x=>items.Count(y=>Matches(y,x))!=1))return null;
        return items.OrderBy(x=>x.Path,StringComparer.Ordinal).ThenBy(x=>x.Line).ToArray();
    }
    [HttpPost("grants"),RequestSizeLimit(8192),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Grant(Guid projectId,Guid chapterId,AuthorGrant input,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Version(s,input.ExpectedChapterVersion);
            var a=Approval(s); var items=await ValidatePins(c,t,s,input.Sources,a,ct);
            Require(items is not null,"AUTHOR_PERMISSION_OR_SOURCE_MISMATCH");
            var id=Guid.NewGuid();
            var pins=JsonSerializer.Serialize(items!.Select(x=>new SourcePin(x.Id,x.Version,x.Sha)).ToArray(),Strict);
            var refId=a!.ApprovalAuditRef;
            Require((bool?)await Scalar(c,t,"SELECT NOT EXISTS(SELECT 1 FROM ms_role_grants WHERE approval_ref=@ref)",ct,("ref",refId))==true,"APPROVAL_ALREADY_RECORDED");
            Require((long)(await Scalar(c,t,"SELECT count(*) FROM ms_role_grants WHERE chapter_id=@ch",ct,("ch",s.Chapter)))!<200,"GRANT_LIMIT");
            await Exec(c,t,"""
                INSERT INTO ms_role_grants(id,owner_id,project_id,outline_id,chapter_id,chapter_version,approval_ref,pins)
                VALUES(@id,@o,@p,@ol,@ch,@v,@ref,CAST(@pins AS jsonb))
                """,ct,("id",id),("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter),("v",s.Version),("ref",refId),("pins",pins));
            return Json(new {grantId=id,chapterVersion=s.Version});
        },ct);
    [HttpGet,SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Read(Guid projectId,Guid chapterId,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            var raw=await Scalar(c,t,"""
            SELECT json_build_object(
             'sources',COALESCE((SELECT json_agg(json_build_object('id',v.id,'version',v.version,'purpose',v.purpose,'commit',v.repository_commit,'path',v.repository_path,'line',v.line_number,'bytes',v.byte_length,'sha',v.sha,'content',v.content,'deactivated',d.source_id IS NOT NULL) ORDER BY v.created_at,v.id)
              FROM ms_role_sources v LEFT JOIN ms_role_deactivations d ON d.source_id=v.id WHERE owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch),'[]'::json),
             'grants',COALESCE((SELECT json_agg(json_build_object('id',id,'chapterVersion',chapter_version,'sources',pins) ORDER BY created_at,id) FROM ms_role_grants WHERE owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch),'[]'::json))::text
            """,ct,("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter));
            using var doc=JsonDocument.Parse((string)raw!);
            return Json(new {chapterVersion=s.Version,sources=doc.RootElement.GetProperty("sources"),grants=doc.RootElement.GetProperty("grants"),approvalAvailable=Approval(s) is not null});
        },ct);
    [HttpGet("preview"),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Preview(Guid projectId,Guid chapterId,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Guid? grant=null;string? version=null, approvalRef=null,pins=null;
            await using(var cmd=Cmd(c,t,"""
              SELECT id,chapter_version,approval_ref,pins::text FROM ms_role_grants WHERE owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch ORDER BY created_at DESC,id DESC LIMIT 1
              """,("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter)))
            await using(var r=await cmd.ExecuteReaderAsync(ct))
              if(await r.ReadAsync(ct)){grant=r.GetGuid(0);version=r.GetString(1);approvalRef=r.GetString(2);pins=r.GetString(3);}
            var a=Approval(s); Metadata[]? items=null;
            if(version==s.Version&&a is not null&&a.ApprovalAuditRef==approvalRef&&pins is not null)
                items=await ValidatePins(c,t,s,JsonSerializer.Deserialize<SourcePin[]>(pins,Strict),a,ct);
            var allowed=items??Array.Empty<Metadata>();
            return Json(new {scope=new{s.Project,s.Outline,s.Chapter,s.Version},grantId=grant,eligible=items is not null,
                status=items is null?"NOT_AUTHORIZED_OR_STALE":"MATERIAL_SCOPE_ONLY",writer=allowed,semanticJudge=allowed,
                currentOriginal="MISSING",blindReader="AWAITING_ANONYMOUS_CURRENT_ORIGINAL",judgeOnly=Array.Empty<Metadata>(),nativeMapping="NOT_READY"});
        },ct);
}
