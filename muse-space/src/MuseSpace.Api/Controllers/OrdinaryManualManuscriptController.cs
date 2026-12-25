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
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/manual-manuscript-v1")]
public sealed class OrdinaryManualManuscriptController(MuseSpaceDbContext db, IConfiguration cfg, IWebHostEnvironment host) : ControllerBase
{
    public sealed record SaveVersion(string? Content, Guid? ExpectedChoiceId, long? ExpectedGeneration,
        Guid? ParentChoiceId, long? ParentGeneration);
    public sealed record ChooseVersion(Guid VersionId, Guid RequestId, Guid? ExpectedChoiceId, long? ExpectedGeneration);
    private sealed record Scope(Guid Owner, Guid Project, Guid Outline, Guid Chapter, int Number);
    private sealed record Pointer(Guid? Id,long Generation,bool Eligible);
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
    private static bool Expected(Guid? id,long? gen) => gen is >=0 && id!=Nil && (id is null)==(gen==0);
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
        // The ordinary chapter editor can change ordering/placement independently. Never silently
        // reinterpret a prior manual pin in a moved scope or a changed predecessor relationship.
        Require((bool?)await Scalar(c,t,"""
            SELECT NOT EXISTS (
                SELECT 1 FROM ms_manual_versions v JOIN chapters vc ON vc."Id"=v.chapter_id
                LEFT JOIN ms_manual_choices pc ON pc.id=v.parent_choice_id AND pc.generation=v.parent_generation
                LEFT JOIN ms_manual_versions pv ON pv.id=pc.version_id
                LEFT JOIN chapters pch ON pch."Id"=pc.chapter_id
                WHERE (v.project_id=@p OR vc."StoryProjectId"=@p) AND
                  (v.owner_id<>@own OR v.project_id<>@p OR vc."StoryProjectId"<>@p OR v.outline_id<>vc."StoryOutlineId"
                   OR vc."Number"<1 OR (vc."Number"=1 AND v.parent_choice_id IS NOT NULL)
                   OR (vc."Number">1 AND (v.parent_choice_id IS NULL OR pc.id IS NULL OR pv.id IS NULL OR pch."Id" IS NULL
                      OR pv.owner_id<>v.owner_id OR pv.project_id<>v.project_id OR pv.outline_id<>v.outline_id
                      OR pch."StoryProjectId"<>@p OR pch."StoryOutlineId"<>vc."StoryOutlineId" OR pch."Number"<>vc."Number"-1))))
            """,ct,("p",p),("own",owner))==true,"CHAPTER_STRUCTURE_CHANGED");
        await using var cmd=Cmd(c,t,"""
            SELECT c."StoryOutlineId",c."Number" FROM chapters c JOIN story_outlines o ON o."Id"=c."StoryOutlineId"
             WHERE c."Id"=@ch AND c."StoryProjectId"=@p AND o."StoryProjectId"=@p
            """,("p",p),("ch",ch));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        Require(await r.ReadAsync(ct),"SCOPE_NOT_FOUND",404);
        return new(owner,p,r.GetGuid(0),ch,r.GetInt32(1));
    }
    private async Task<Pointer> Current(NpgsqlConnection c,NpgsqlTransaction t,Scope scope,Guid chapter,CancellationToken ct)
    {
        await using var cmd=Cmd(c,t,"""
            WITH RECURSIVE pins(id,generation,chapter_id,version_id,parent_choice_id,parent_generation) AS (
                SELECT k.choice_id,k.generation,k.chapter_id,sc.version_id,v.parent_choice_id,v.parent_generation
                FROM ms_manual_current k JOIN ms_manual_choices sc ON sc.id=k.choice_id AND sc.chapter_id=k.chapter_id
                JOIN ms_manual_versions v ON v.id=sc.version_id
                WHERE k.chapter_id=@ch AND v.owner_id=@own AND v.project_id=@p AND v.outline_id=@o
                UNION
                SELECT sc.id,sc.generation,sc.chapter_id,sc.version_id,v.parent_choice_id,v.parent_generation
                FROM pins a JOIN ms_manual_choices sc ON sc.id=a.parent_choice_id AND sc.generation=a.parent_generation
                JOIN ms_manual_versions v ON v.id=sc.version_id
                WHERE v.owner_id=@own AND v.project_id=@p AND v.outline_id=@o)
            SELECT root.id,root.generation,NOT EXISTS (
                SELECT 1 FROM pins a LEFT JOIN ms_manual_current live ON live.chapter_id=a.chapter_id
                    AND live.choice_id=a.id AND live.generation=a.generation
                LEFT JOIN ms_manual_invalidations inv ON inv.version_id=a.version_id
                LEFT JOIN pins parent ON parent.id=a.parent_choice_id AND parent.generation=a.parent_generation
                WHERE live.chapter_id IS NULL OR inv.version_id IS NOT NULL OR
                   (a.parent_choice_id IS NOT NULL AND parent.id IS NULL))
            FROM pins root WHERE root.chapter_id=@ch
            """,("ch",chapter),("own",scope.Owner),("p",scope.Project),("o",scope.Outline));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?new(r.GetGuid(0),r.GetInt64(1),r.GetBoolean(2)):new(null,0,false);
    }
    private async Task<Pointer> Parent(NpgsqlConnection c,NpgsqlTransaction t,Scope s,CancellationToken ct)
    {
        if(s.Number==1)return new(null,0,true);
        var prev=await Scalar(c,t,"""
            SELECT "Id" FROM chapters WHERE "StoryProjectId"=@p AND "StoryOutlineId"=@o AND "Number"=@n
            """,ct,("p",s.Project),("o",s.Outline),("n",s.Number-1));
        return prev is Guid id?await Current(c,t,s,id,ct):new(null,0,false);
    }
    private static bool Match(Pointer a,Guid? id,long? gen)=>a.Id==id&&a.Generation==gen;
    private async Task<ActionResult<ApiResponse<JsonElement?>>> Run(Guid p,Guid ch,
        Func<NpgsqlConnection,NpgsqlTransaction,Scope,Task<JsonElement>> work,CancellationToken ct)
    {
        Response.Headers.CacheControl="no-store";
        if(!cfg.GetValue<bool>("OrdinaryManualManuscript:Enabled")||host.IsEnvironment("DotCloudPrivate")||
            NativeFirstCaseApproval.IsConfigured||LocalDotPhases.Enabled||LocalIdentityPolicyPin.RoleLifecycleRequested)
            return NotFound(ApiResponse<JsonElement?>.Fail("MANUAL_DISABLED"));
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
    [HttpGet, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Read(Guid projectId,Guid chapterId,CancellationToken ct) =>
        Run(projectId,chapterId,async(c,t,s)=>{
            var cur=await Current(c,t,s,s.Chapter,ct);var parent=await Parent(c,t,s,ct);
            var raw=await Scalar(c,t,"""
                SELECT json_build_object(
                  'versions',COALESCE((SELECT json_agg(json_build_object('id',v.id,'content',v.content,
                   'contentSha',v.content_sha,'origin',v.origin,'parentChoiceId',v.parent_choice_id,
                   'parentGeneration',v.parent_generation,'createdAt',v.created_at,'stale',x.version_id IS NOT NULL,
                   'invalidatedByChoiceId',x.caused_by_choice_id) ORDER BY v.created_at,v.id)
                   FROM ms_manual_versions v LEFT JOIN ms_manual_invalidations x ON x.version_id=v.id
                   WHERE v.chapter_id=@ch AND v.owner_id=@own AND v.project_id=@p AND v.outline_id=@o),'[]'::json),
                  'choices',COALESCE((SELECT json_agg(json_build_object('id',sc.id,'versionId',sc.version_id,'generation',sc.generation,
                   'expectedChoiceId',sc.expected_choice_id,'expectedGeneration',sc.expected_generation,'requestId',sc.request_id,'chosenAt',sc.chosen_at)
                   ORDER BY sc.generation) FROM ms_manual_choices sc JOIN ms_manual_versions v ON v.id=sc.version_id
                   WHERE sc.chapter_id=@ch AND v.owner_id=@own AND v.project_id=@p AND v.outline_id=@o),'[]'::json))::text
                """,ct,("ch",s.Chapter),("own",s.Owner),("p",s.Project),("o",s.Outline));
            using var doc=JsonDocument.Parse((string)raw!);
            return Json(new { scope=new {s.Project,s.Outline,s.Chapter,s.Number},current=cur,parent,
                versions=doc.RootElement.GetProperty("versions"),choices=doc.RootElement.GetProperty("choices") });
        },ct);
    [HttpPost("versions"), RequestSizeLimit(400000), SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Save(Guid projectId,Guid chapterId,SaveVersion input,CancellationToken ct) =>
        Run(projectId,chapterId,async(c,t,s)=>{
            Require(input.Content is not null&&!string.IsNullOrWhiteSpace(input.Content)&&Expected(input.ExpectedChoiceId,input.ExpectedGeneration)&&Expected(input.ParentChoiceId,input.ParentGeneration),"INVALID_VERSION",400);
            byte[] bytes;
            try{bytes=Utf8.GetBytes(input.Content!);}catch(EncoderFallbackException){throw new Rejected("INVALID_TEXT",400);}
            Require(bytes.Length<=65536&&input.Content!.IndexOf('\0')<0,"INVALID_TEXT",400);
            var cur=await Current(c,t,s,s.Chapter,ct);
            Require(Match(cur,input.ExpectedChoiceId,input.ExpectedGeneration),"EXPECTED_SELECTION_STALE");
            var parent=await Parent(c,t,s,ct);
            Require(parent.Eligible&&Match(parent,input.ParentChoiceId,input.ParentGeneration),"PARENT_SELECTION_STALE");
            Require((long)(await Scalar(c,t,"SELECT count(*) FROM ms_manual_versions WHERE chapter_id=@ch",ct,("ch",s.Chapter)))!<200,"VERSION_LIMIT");
            var id=Guid.NewGuid();var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
            await Exec(c,t,"""
                INSERT INTO ms_manual_versions(id,owner_id,project_id,outline_id,chapter_id,content,content_sha,origin,parent_choice_id,parent_generation)
                VALUES(@id,@own,@p,@o,@ch,@body,@hash,'manual',@parent,NULLIF(@parent_gen,0))
                """,ct,("id",id),("own",s.Owner),("p",s.Project),("o",s.Outline),("ch",s.Chapter),("body",input.Content),("hash",hash),("parent",parent.Id),("parent_gen",parent.Generation));
            return Json(new {id,contentSha=hash,origin="manual"});
        },ct);

    [HttpPost("choices"), RequestSizeLimit(8192), SkipLlmPreference]
    public Task<ActionResult<ApiResponse<JsonElement?>>> Choose(Guid projectId,Guid chapterId,ChooseVersion input,CancellationToken ct) =>
        Run(projectId,chapterId,async(c,t,s)=>{
            Require(input.VersionId!=Nil&&input.RequestId!=Nil&&Expected(input.ExpectedChoiceId,input.ExpectedGeneration),"INVALID_CHOICE",400);
            // Idempotency is checked before current generation, but mismatched replay never inserts.
            await using(var replay=Cmd(c,t,"""
              SELECT id,version_id,generation,expected_choice_id,expected_generation FROM ms_manual_choices
                WHERE chapter_id=@ch AND request_id=@req
            """,("ch",s.Chapter),("req",input.RequestId)))
            await using(var r=await replay.ExecuteReaderAsync(ct))
                if(await r.ReadAsync(ct)){
                    var oldExpected=r.IsDBNull(3)?(Guid?)null:r.GetGuid(3);
                    Require(r.GetGuid(1)==input.VersionId&&oldExpected==input.ExpectedChoiceId&&r.GetInt64(4)==input.ExpectedGeneration,"REQUEST_REPLAY_MISMATCH");
                    return Json(new {id=r.GetGuid(0),versionId=r.GetGuid(1),generation=r.GetInt64(2),replay=true});
                }
            var cur=await Current(c,t,s,s.Chapter,ct);
            Require(Match(cur,input.ExpectedChoiceId,input.ExpectedGeneration),"EXPECTED_SELECTION_STALE");
            var parent=await Parent(c,t,s,ct);
            Require(parent.Eligible,"PARENT_SELECTION_STALE");
            Require((bool?)await Scalar(c,t,"""
                SELECT true FROM ms_manual_versions v WHERE v.id=@v AND v.chapter_id=@ch AND v.owner_id=@own
                   AND v.project_id=@p AND v.outline_id=@o AND v.origin='manual'
                   AND v.parent_choice_id IS NOT DISTINCT FROM @pa AND COALESCE(v.parent_generation,0)=@pg
                   AND NOT EXISTS(SELECT 1 FROM ms_manual_invalidations i WHERE i.version_id=v.id)
                """,ct,("v",input.VersionId),("ch",s.Chapter),("own",s.Owner),("p",s.Project),("o",s.Outline),("pa",parent.Id),("pg",parent.Generation))==true,"CANDIDATE_NOT_ELIGIBLE");
            Require(cur.Generation<10000,"CHOICE_LIMIT");
            var id=Guid.NewGuid();var generation=cur.Generation+1;
            await Exec(c,t,"""
                INSERT INTO ms_manual_choices(id,chapter_id,version_id,generation,expected_choice_id,expected_generation,request_id)
                VALUES(@id,@ch,@v,@gen,@old,@oldgen,@req)
                """,ct,("id",id),("ch",s.Chapter),("v",input.VersionId),("gen",generation),("old",cur.Id),("oldgen",cur.Generation),("req",input.RequestId));
            // A failed following DB statement rolls back the previously appended decision too.
            await Exec(c,t,"""
                INSERT INTO ms_manual_current(chapter_id,choice_id,generation) VALUES(@ch,@id,@gen)
                ON CONFLICT(chapter_id) DO UPDATE SET choice_id=EXCLUDED.choice_id,generation=EXCLUDED.generation
                """,ct,("id",id),("ch",s.Chapter),("gen",generation));
            if(cur.Id is Guid old)
                await Exec(c,t,"""
                    WITH RECURSIVE downstream(choice_id) AS (
                       SELECT @old::uuid UNION
                       SELECT c.id FROM downstream d JOIN ms_manual_versions v ON v.parent_choice_id=d.choice_id
                       JOIN ms_manual_choices c ON c.version_id=v.id
                       WHERE v.project_id=@p AND v.outline_id=@o AND v.owner_id=@own
                    )
                    INSERT INTO ms_manual_invalidations(version_id,caused_by_choice_id)
                    SELECT v.id,@new FROM ms_manual_versions v JOIN downstream d ON d.choice_id=v.parent_choice_id
                    WHERE v.project_id=@p AND v.outline_id=@o AND v.owner_id=@own
                    ON CONFLICT(version_id) DO NOTHING
                    """,ct,("old",old),("new",id),("p",s.Project),("o",s.Outline),("own",s.Owner));
            return Json(new {id,versionId=input.VersionId,generation,replay=false});
        },ct);
}
