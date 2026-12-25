using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MuseSpace.Api.Authorization;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Infrastructure.Drafting.Steps;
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
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/prepared-continuation-materials-v1")]
public sealed class PreparedContinuationMaterialsController(MuseSpaceDbContext db, IConfiguration cfg, IWebHostEnvironment host, IPromptTemplateProvider templateProvider, IPromptTemplateRenderer renderer, ITokenCounter tokenCounter) : ControllerBase
{
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record AddSource(string? Purpose,string? Commit,string? Path,int Line,string? Content,string? ExpectedChapterVersion);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record DeactivateSource(Guid SourceId,int Version,string? ExpectedChapterVersion);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record SourcePin(Guid SourceId,int Version,string? Sha);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record AuthorGrant(string? ExpectedChapterVersion,SourcePin[]? Sources);
    private sealed record Scope(Guid Owner, Guid Project, Guid Outline, Guid Chapter, int Number,string Version,string? Title,string? Goal,string? Plan,string? Identity,bool IdentityStale,PreparedContinuationSourceGrant.Parent Parent);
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
        Require(LocalIdentityPolicyPin.NativeRoleSetupMatches(owner,p,prepared.Outline,ch),"PREPARED_SCOPE_REQUIRED",404);
        Require((bool?)await Scalar(c,t,"""
            SELECT EXISTS(SELECT 1 FROM outline_chains WHERE "Id"=@branch AND "StoryProjectId"=@p AND "Mode"=0)
            AND EXISTS(SELECT 1 FROM story_outlines WHERE "Id"=@prepared AND "StoryProjectId"=@p AND "ChainId"=@branch AND "ChainIndex"=1 AND "Mode"=0 AND "IsDefault" AND "PreviousOutlineId" IS NULL AND "SourceNovelId" IS NULL AND "SourceRangeStart" IS NULL AND "SourceRangeEnd" IS NULL AND COALESCE("BranchTopic",'')='' AND COALESCE("ContinuationAnchor",'')='')
            AND NOT EXISTS(SELECT 1 FROM story_outlines WHERE "StoryProjectId"=@p AND "Id"<>@prepared)
            AND EXISTS(SELECT 1 FROM ms_prepared_role_targets WHERE project_id=@p AND owner_id=@o AND outline_id=@prepared)
            AND NOT EXISTS(SELECT 1 FROM chapters WHERE "StoryProjectId"=@p AND "Id"=@ch AND ("Status"<>0 OR "DraftText" IS NOT NULL OR "FinalText" IS NOT NULL OR "DraftSummary" IS NOT NULL OR "LastDraftTaskId" IS NOT NULL OR "ContractSnapshot" IS NOT NULL OR COALESCE("Conflict",'')<>'' OR COALESCE("EmotionCurve",'')<>'' OR COALESCE(cardinality("KeyCharacterIds"),0)<>0 OR COALESCE(cardinality("MustIncludePoints"),0)<>0 OR "AllowedRevealLevel" IS NOT NULL OR "SourceSuggestionId" IS NOT NULL))
            AND NOT EXISTS(SELECT 1 FROM background_tasks bt WHERE bt."StoryProjectId"=@p AND NOT EXISTS(SELECT 1 FROM chapters c WHERE c."StoryProjectId"=@p AND c."Id"<>@ch AND c."Id"=bt."ChapterId" AND c."LastDraftTaskId"=bt."Id"))
            """,ct,("p",p),("prepared",prepared.Outline),("branch",prepared.Branch),("ch",ch),("o",owner))==true,"PREPARED_SCOPE_REQUIRED",404);
        var target=await db.Chapters.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==ch&&x.StoryProjectId==p&&x.StoryOutlineId==prepared.Outline,ct);
        Require(target is not null&&target.Number is >=2 and <=8,"SCOPE_NOT_FOUND",404);
        var parent=await PreparedContinuationSourceGrant.ReadParentAsync(db,owner,p,prepared.Outline,ch,target!.Number,ct);
        Require(parent is not null,"SELECTED_PARENT_NOT_VERIFIED");
        return new(owner,p,prepared.Outline,ch,target.Number,target.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),target.Title,target.Goal,target.Summary,target.IdentityPolicyJson,target.IdentityPolicyStale,parent!);
    }
    private async Task<ActionResult<ApiResponse<JsonElement?>>> Run(Guid p,Guid ch,
        Func<NpgsqlConnection,NpgsqlTransaction,Scope,Task<JsonElement>> work,CancellationToken ct)
    {
        Response.Headers.CacheControl="no-store";
        if(!cfg.GetValue<bool>("PreparedContinuationMaterials:Enabled")||!cfg.GetValue<bool>("FirstCaseNativeDraft:Enabled")||host.IsEnvironment("DotCloudPrivate")||
            NativeFirstCaseApproval.IsConfigured||LocalDotPhases.Enabled||LocalIdentityPolicyPin.RoleLifecycleRequested)
            return NotFound(ApiResponse<JsonElement?>.Fail("ROLE_MATERIALS_DISABLED"));
        if(!ProjectRequesterIdentity.TryRead(User,out var uid)||uid is not Guid o)
            return Unauthorized(ApiResponse<JsonElement?>.Fail("USER_REQUIRED"));
        if(Request.Query.Count!=0) return BadRequest(ApiResponse<JsonElement?>.Fail("INVALID_QUERY"));
        await db.Database.OpenConnectionAsync(ct);
        var c=(NpgsqlConnection)db.Database.GetDbConnection();
        await using var t=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using var ef=await db.Database.UseTransactionAsync(t,ct);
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


    private static PreparedContinuationSourceGrant.Trusted? Approval(Scope s){
        var t=PreparedContinuationSourceGrant.ReadTrusted(s.Owner,s.Project,s.Outline,s.Chapter,s.Number,s.Version);
        return t is not null&&t.Value.Prior.SequenceEqual(s.Parent.Pins)&&t.Value.InheritedIdentitySha256==NativeFirstCaseApproval.TextSha(s.Parent.IdentityJson)?t:null;
    }
    private static void Version(Scope s,string? expected)=>Require(expected==s.Version,"CHAPTER_VERSION_STALE");
    private async Task<bool> Marker(NpgsqlConnection c,NpgsqlTransaction t,Scope s,string approvalRef,CancellationToken ct)=>
        (bool?)await Scalar(c,t,"""
          SELECT true FROM ms_continuation_targets WHERE chapter_id=@ch AND owner_id=@o AND project_id=@p AND outline_id=@ol AND approval_ref=@ref
          """,ct,("ch",s.Chapter),("o",s.Owner),("p",s.Project),("ol",s.Outline),("ref",approvalRef))==true;
    [HttpPost("sources"),RequestSizeLimit(400000),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Add(Guid projectId,Guid chapterId,AddSource input,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Version(s,input.ExpectedChapterVersion);
            var trusted=Approval(s);
            byte[] bytes;try{bytes=Utf8.GetBytes(input.Content??"");}catch(EncoderFallbackException){throw new Rejected("INVALID_CONTENT",400);}
            var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
            Require(trusted is not null&&input.Content is not null&&!input.Content.Any(ch=>ch is '\r' or '\n' or '\0')&&
                trusted.Value.Sources.Contains(new PreparedRoleSourceGrant.Fact(input.Purpose!,input.Commit!,input.Path!,input.Line,bytes.Length,hash)),"AUTHOR_PERMISSION_OR_SOURCE_MISMATCH");
            var a=trusted!.Value;
            await Exec(c,t,"""
              INSERT INTO ms_continuation_targets(chapter_id,owner_id,project_id,outline_id,chapter_number,initial_version,approval_ref)
              VALUES(@ch,@o,@p,@ol,@number,@v,@ref) ON CONFLICT(chapter_id) DO NOTHING
              """,ct,("ch",s.Chapter),("o",s.Owner),("p",s.Project),("ol",s.Outline),("v",s.Version),("ref",a.ApprovalAuditRef),("number",s.Number));
            Require(await Marker(c,t,s,a.ApprovalAuditRef,ct),"PREPARED_MARKER_MISMATCH");
            Require((long)(await Scalar(c,t,"SELECT count(*) FROM ms_continuation_sources WHERE chapter_id=@ch",ct,("ch",s.Chapter)))!<200,"SOURCE_LIMIT");
            var id=Guid.NewGuid();
            await Exec(c,t,"""
              INSERT INTO ms_continuation_sources(id,owner_id,project_id,outline_id,chapter_id,version,purpose,repository_commit,repository_path,line_number,content,byte_length,sha)
               VALUES(@id,@o,@p,@ol,@ch,1,@purpose,@commit,@path,@line,@content,@bytes,@sha)
              """,ct,("id",id),("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter),("purpose",input.Purpose),("commit",input.Commit),("path",input.Path),("line",input.Line),("content",input.Content),("bytes",bytes.Length),("sha",hash));
            return Json(new {id,version=1,sha=hash,bytes=bytes.Length});
        },ct);
    [HttpPost("deactivate"),RequestSizeLimit(8192),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Deactivate(Guid projectId,Guid chapterId,DeactivateSource input,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Version(s,input.ExpectedChapterVersion);
            Require(await Exec(c,t,"""
               INSERT INTO ms_continuation_deactivations(source_id)
               SELECT id FROM ms_continuation_sources WHERE id=@id AND chapter_id=@ch AND owner_id=@o AND project_id=@p AND outline_id=@ol AND version=@v
                 AND NOT EXISTS(SELECT 1 FROM ms_continuation_deactivations d WHERE d.source_id=ms_continuation_sources.id)
              """,ct,("id",input.SourceId),("ch",s.Chapter),("o",s.Owner),("p",s.Project),("ol",s.Outline),("v",input.Version))==1,"SOURCE_NOT_ACTIVE");
            return Json(new {id=input.SourceId,deactivated=true});
        },ct);
    [HttpPost("grants"),RequestSizeLimit(8192),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Grant(Guid projectId,Guid chapterId,AuthorGrant input,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Version(s,input.ExpectedChapterVersion);
            var trusted=Approval(s);
            Require(trusted is not null&&input.Sources is not null&&input.Sources.Length==trusted.Value.Sources.Length&&!s.IdentityStale,"AUTHOR_PERMISSION_OR_SOURCE_MISMATCH");
            var a=trusted!.Value;
            Require(await Marker(c,t,s,a.ApprovalAuditRef,ct),"PREPARED_MARKER_MISMATCH");
            Require(input.Sources!.All(x=>x is not null&&x.Sha is not null),"AUTHOR_PERMISSION_OR_SOURCE_MISMATCH");
            var pins=input.Sources!.Select(x=>new PreparedRoleSourceGrant.Pin(x.SourceId,x.Version,x.Sha!)).ToArray();
            var items=await PreparedContinuationSourceGrant.ReadItems(c,t,a,pins,ct);
            var derived=items is null?null:PreparedContinuationSourceGrant.Derive(trusted,items,s.Parent);
            Require(derived is not null&&PreparedContinuationSourceGrant.MatchesFields(derived,s.Title,s.Goal,s.Plan,s.Identity),"TARGET_SOURCE_MAPPING_MISMATCH");
            Require((bool?)await Scalar(c,t,"SELECT NOT EXISTS(SELECT 1 FROM ms_continuation_grants WHERE approval_ref=@ref)",ct,("ref",a.ApprovalAuditRef))==true,"APPROVAL_ALREADY_RECORDED");
            var id=Guid.NewGuid();
            var hash=PreparedContinuationSourceGrant.Digest(trusted,id,pins,derived!);
            await Exec(c,t,"""
               INSERT INTO ms_continuation_grants(id,owner_id,project_id,outline_id,chapter_id,chapter_version,approval_ref,manifest_sha,grant_sha,pins)
               VALUES(@id,@o,@p,@ol,@ch,@v,@ref,@m,@g,CAST(@pins AS jsonb))
              """,ct,("id",id),("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter),("v",s.Version),("ref",a.ApprovalAuditRef),("m",trusted.Sha),("g",hash),("pins",JsonSerializer.Serialize(pins,PreparedRoleSourceGrant.Wire)));
            return Json(new {grantId=id,grantSha256=hash,chapterVersion=s.Version});
        },ct);
    [HttpGet,SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Read(Guid projectId,Guid chapterId,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            var raw=await Scalar(c,t,"""
             SELECT json_build_object(
             'sources',COALESCE((SELECT json_agg(json_build_object('id',v.id,'version',v.version,'purpose',v.purpose,'commit',v.repository_commit,'path',v.repository_path,'line',v.line_number,'bytes',v.byte_length,'sha',v.sha,'content',v.content,'deactivated',d.source_id IS NOT NULL) ORDER BY v.created_at,v.id)
               FROM ms_continuation_sources v LEFT JOIN ms_continuation_deactivations d ON d.source_id=v.id WHERE owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch),'[]'::json),
             'grants',COALESCE((SELECT json_agg(json_build_object('id',id,'chapterVersion',chapter_version,'sources',pins,'grantSha256',grant_sha) ORDER BY created_at,id) FROM ms_continuation_grants WHERE owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch),'[]'::json))::text
             """,ct,("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter));
            using var doc=JsonDocument.Parse((string)raw!);
            return Json(new {chapterVersion=s.Version,sources=doc.RootElement.GetProperty("sources"),grants=doc.RootElement.GetProperty("grants"),approvalAvailable=Approval(s) is not null,expectedSourceCount=Approval(s)?.Value.Sources.Length??0,continuation=true,identityImportAvailable=Approval(s) is not null&&s.IdentityStale&&s.Identity==PreparedContinuationSourceGrant.InheritedPolicy(s.Parent)});
        },ct);
    [HttpGet("identity-import"),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> IdentityImport(Guid projectId,Guid chapterId,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            var trusted=Approval(s);
            Require(trusted is not null&&s.IdentityStale&&s.Identity==PreparedContinuationSourceGrant.InheritedPolicy(s.Parent),"IDENTITY_IMPORT_NOT_AVAILABLE");
            var a=trusted!.Value;
            Require(await Marker(c,t,s,a.ApprovalAuditRef,ct),"PREPARED_MARKER_MISMATCH");
            var pins=new List<PreparedRoleSourceGrant.Pin>();
            foreach(var f in a.Sources){
                await using var cmd=Cmd(c,t,"""
                  SELECT id,version,sha FROM ms_continuation_sources WHERE owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch
                  AND purpose=@purpose AND repository_commit=@commit AND repository_path=@path AND line_number=@line AND byte_length=@bytes AND sha=@sha
                  AND NOT EXISTS(SELECT 1 FROM ms_continuation_deactivations d WHERE d.source_id=ms_continuation_sources.id)
                  """,("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter),("purpose",f.Purpose),("commit",f.Commit),("path",f.Path),("line",f.Line),("bytes",f.Bytes),("sha",f.Sha));
                await using var row=await cmd.ExecuteReaderAsync(ct);
                Require(await row.ReadAsync(ct),"IDENTITY_IMPORT_NOT_AVAILABLE");
                pins.Add(new(row.GetGuid(0),row.GetInt32(1),row.GetString(2)));
                Require(!await row.ReadAsync(ct),"AMBIGUOUS_SOURCE");
            }
            var items=await PreparedContinuationSourceGrant.ReadItems(c,t,a,pins.ToArray(),ct);
            var d=items is null?null:PreparedContinuationSourceGrant.Derive(trusted,items,s.Parent);
            Require(d is not null&&d.Title==s.Title&&d.Goal==s.Goal&&d.Plan==s.Plan,"TARGET_SOURCE_MAPPING_MISMATCH");
            using var policy=JsonDocument.Parse(d!.IdentityJson);
            return Json(new {scope=new{s.Owner,s.Project,s.Outline,s.Chapter,s.Version},policy=policy.RootElement,
              identitySha256=Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(d.IdentityJson))),inheritedIdentitySha256=Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(s.Identity!))),requiresExplicitIdentityPut=true,
              grantsMaterialPermission=false,dispatchAuthorized=false});
        },ct);

    [HttpGet("preview"),SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Preview(Guid projectId,Guid chapterId,CancellationToken ct)=>
        Run(projectId,chapterId,async(c,t,s)=>{
            Guid? grant=null;string? version=null,refId=null,manifest=null,hash=null,pins=null;
            await using(var cmd=Cmd(c,t,"""
              SELECT id,chapter_version,approval_ref,manifest_sha,grant_sha,pins::text FROM ms_continuation_grants
              WHERE owner_id=@o AND project_id=@p AND outline_id=@ol AND chapter_id=@ch ORDER BY created_at DESC,id DESC LIMIT 1
              """,("o",s.Owner),("p",s.Project),("ol",s.Outline),("ch",s.Chapter)))
            await using(var r=await cmd.ExecuteReaderAsync(ct))
               if(await r.ReadAsync(ct)){grant=r.GetGuid(0);version=r.GetString(1);refId=r.GetString(2);manifest=r.GetString(3);hash=r.GetString(4);pins=r.GetString(5);}
            var trusted=Approval(s);PreparedRoleSourceGrant.Item[]? items=null;PreparedContinuationSourceGrant.Projection? derived=null;
            if(!s.IdentityStale&&grant.HasValue&&version==s.Version&&trusted is not null&&trusted.Value.ApprovalAuditRef==refId&&trusted.Sha==manifest&&pins is not null&&await Marker(c,t,s,refId!,ct)){
                var pin=JsonSerializer.Deserialize<PreparedRoleSourceGrant.Pin[]>(pins,PreparedRoleSourceGrant.Wire);
                items=await PreparedContinuationSourceGrant.ReadItems(c,t,trusted.Value,pin,ct);
                derived=items is null?null:PreparedContinuationSourceGrant.Derive(trusted,items,s.Parent);
                if(derived is null||!PreparedContinuationSourceGrant.MatchesFields(derived,s.Title,s.Goal,s.Plan,s.Identity)||PreparedContinuationSourceGrant.Digest(trusted,grant.Value,pin!,derived)!=hash)derived=null;
            }
            var allowed=derived is null?Array.Empty<object>():items!.Select(x=>(object)new{x.Id,x.Version,x.Source}).ToArray();
            var style=derived is null?null:Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(PreparedRoleSourceGrant.FormatStyles(derived.Styles))));
            PromptCompileStep.PreparedWriterEvidence? writerPreflight=null;
            if(derived is not null)
            {
                try{
                    var contract=PreparedContinuationSourceGrant.BuildWriterContract(s.Project,s.Outline,s.Chapter,derived);
                    writerPreflight=await PromptCompileStep.PreviewPreparedContinuationWriterAsync(contract,derived.Parent.LatestFinal,templateProvider,renderer,tokenCounter,ct);
                }catch(LocalDotHoldException){throw new Rejected("WRITER_PREFLIGHT_HOLD");}
            }
            return Json(new {scope=new{s.Project,s.Outline,s.Chapter,s.Version},grantId=grant,grantSha256=hash,eligible=derived is not null,
              status=derived is null?"NOT_AUTHORIZED_OR_STALE":"SOURCE_ROLE_MAPPING_ONLY",writer=allowed,semanticJudge=allowed,
              currentOriginal="MISSING",blindReader="AWAITING_ANONYMOUS_CURRENT_ORIGINAL",judgeOnly=Array.Empty<object>(),
              writerPreflight,styleFragmentSha256=style,roleMapping=derived is null?null:trusted!.Value.Actions,prior=derived is null?null:derived.Parent.Pins,nativeMapping="NOT_READY",dispatchAuthorized=false});
        },ct);
}
