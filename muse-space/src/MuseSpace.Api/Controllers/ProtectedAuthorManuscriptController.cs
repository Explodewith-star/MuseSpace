using System.Data;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MuseSpace.Api.Controllers;

[ApiController, Authorize(Roles = "User"), ProjectAccess]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/protected-author-manuscript-v1")]
public sealed class ProtectedAuthorManuscriptController(
    MuseSpaceDbContext db, IConfiguration configuration, IWebHostEnvironment host) : ControllerBase
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SaveVersion(Guid GrantId, Guid RequestId, Guid? ParentId, string? Origin, string? Content);

    public sealed record Version(Guid Id, Guid GrantId, Guid RequestId, int Revision, Guid? ParentId,
        string Origin, string Content, string ContentSha256, DateTime CreatedAt);

    public sealed record Manuscript(Guid GrantId, Version? Version);

    private static readonly UTF8Encoding Utf8 = new(false, true);

    [HttpGet, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> Read(Guid projectId, Guid chapterId, CancellationToken ct) =>
        Run(projectId, chapterId, null, ct);

    [HttpGet("versions/{versionId:guid}"), SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> ReadExact(
        Guid projectId, Guid chapterId, Guid versionId, CancellationToken ct) =>
        Run(projectId, chapterId, null, ct, versionId);

    [HttpPost("versions"), RequestSizeLimit(400_000), SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> Save(
        Guid projectId, Guid chapterId, SaveVersion input, CancellationToken ct) =>
        Run(projectId, chapterId, input, ct);

    private async Task<ActionResult<ApiResponse<Manuscript>>> Run(
        Guid project, Guid chapter, SaveVersion? input, CancellationToken ct, Guid? versionId = null)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ProtectedAuthorFixture.IsEnabled(configuration, host.EnvironmentName))
            return NotFound(ApiResponse<Manuscript>.Fail("协作稿入口未开放。"));
        if (!ProjectRequesterIdentity.TryRead(User, out var actor) || actor is not Guid owner)
            return Unauthorized(ApiResponse<Manuscript>.Fail("需要项目所有者账号。"));
        if (input is not null && !Valid(input))
            return BadRequest(ApiResponse<Manuscript>.Fail("协作稿版本参数无效。"));

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'; SET LOCAL statement_timeout='15s'", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT 1 FROM story_projects WHERE "Id"={project} AND "UserId"={owner} FOR UPDATE
                """, ct);
            // The scope lookup under the project lock confirms ownership and the prepared original outline.
            var target = await NativeFirstCaseScope.ReadAsync(db, configuration, owner, project, chapter, ct);
            if (target is null || target.Chapter.Number != 2)
                return NotFound(ApiResponse<Manuscript>.Fail("未找到受保护章节。"));

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT 1 FROM story_outlines WHERE "Id"={target.OutlineId} FOR SHARE
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT 1 FROM chapters WHERE "StoryOutlineId"={target.OutlineId}
                    AND "StoryProjectId"={project} AND "Number" IN (1,2) ORDER BY "Number" FOR SHARE
                """, ct);
            var grant = await ReadGrant(project, chapter, target.OutlineId, owner, transaction, ct);
            if (grant is null || input is not null && input.GrantId != grant.Id ||
                await StagedDerivedPublication.ReadRoleSelectionIdAsync(db, owner, project, target.OutlineId,
                    grant.PreviousChapter, ct) != grant.Selection)
                return Held();

            var latest = await ReadVersion(chapter, grant.Id, null, versionId, transaction, ct);
            if (input is null)
            {
                if (versionId is not null && latest is null)
                    return NotFound(ApiResponse<Manuscript>.Fail("未找到当前授权下的协作稿版本。"));
                return Ok(ApiResponse<Manuscript>.Ok(new(grant.Id, latest)));
            }

            var prior = await ReadVersion(chapter, grant.Id, input.RequestId, null, transaction, ct);
            if (prior is not null)
                return prior.GrantId == grant.Id && prior.ParentId == input.ParentId &&
                    prior.Origin == input.Origin && prior.Content == input.Content
                    ? Ok(ApiResponse<Manuscript>.Ok(new(grant.Id, prior)))
                    : Held();
            if (latest?.Id != input.ParentId)
                return Held();

            var id = Guid.NewGuid();
            var revision = (latest?.Revision ?? 0) + 1;
            var sha = NativeFirstCaseApproval.TextSha(input.Content!);
            await using var insert = Command(transaction, """
                INSERT INTO ms_author_collaboration_versions
                    (id, grant_id, chapter_id, request_id, revision, parent_id, origin, content, content_sha)
                SELECT @id, g.id, g.chapter_id, @request, @revision, @parent, @origin, @content, @sha
                FROM ms_author_collaboration_grants g
                WHERE g.id=@grant AND g.revoked_at IS NULL AND g.expires_at > clock_timestamp()
                RETURNING created_at
                """, ("id", id), ("grant", grant.Id), ("request", input.RequestId), ("revision", revision),
                ("parent", input.ParentId), ("origin", input.Origin), ("content", input.Content), ("sha", sha));
            if (await insert.ExecuteScalarAsync(ct) is not DateTime created)
                return Held();
            await transaction.CommitAsync(ct);
            return Ok(ApiResponse<Manuscript>.Ok(new(grant.Id,
                new(id, grant.Id, input.RequestId, revision, input.ParentId, input.Origin!, input.Content!, sha, created))));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is PostgresException or LocalDotHoldException or System.Text.Json.JsonException or IOException)
        {
            return Held();
        }
    }

    private sealed record Grant(Guid Id, Guid PreviousChapter, Guid Selection);

    private async Task<Grant?> ReadGrant(Guid project, Guid chapter, Guid outline, Guid owner,
        IDbContextTransaction transaction, CancellationToken ct)
    {
        await using var command = Command(transaction, """
            SELECT g.id,g.previous_chapter_id,g.previous_selection_id
            FROM ms_author_collaboration_grants g
            JOIN chapters c ON c."Id"=g.chapter_id AND c."StoryProjectId"=g.project_id AND c."StoryOutlineId"=g.outline_id
            JOIN story_outlines o ON o."Id"=g.outline_id AND o."StoryProjectId"=g.project_id
            JOIN chapters p ON p."Id"=g.previous_chapter_id AND p."StoryProjectId"=g.project_id AND p."StoryOutlineId"=g.outline_id
            WHERE g.project_id=@project AND g.chapter_id=@chapter AND g.outline_id=@outline AND g.owner_id=@owner
                AND g.revoked_at IS NULL AND g.expires_at > clock_timestamp()
                AND c."Number"=2 AND c."FinalText" IS NULL AND p."Number"=1 AND c.xmin::text::bigint=g.chapter_version
                AND o."UpdatedAt"=g.outline_updated_at AND p.xmin::text::bigint=g.previous_version
                AND p."FinalText" IS NOT NULL
                AND encode(sha256(convert_to(p."FinalText",'UTF8')),'hex')=g.previous_sha
                AND cardinality(g.source_ids)=(
                    SELECT count(DISTINCT s.id)
                    FROM unnest(g.source_ids,g.source_versions,g.source_sha256) AS permitted(id,version,sha)
                    JOIN ms_continuation_sources s ON s.id=permitted.id AND s.version=permitted.version AND s.sha=permitted.sha
                    WHERE s.owner_id=g.owner_id AND s.project_id=g.project_id
                        AND s.outline_id=g.outline_id AND s.chapter_id=g.chapter_id
                        AND encode(sha256(convert_to(s.content,'UTF8')),'hex')=permitted.sha
                        AND NOT EXISTS (SELECT 1 FROM ms_continuation_deactivations d WHERE d.source_id=s.id))
            FOR UPDATE OF g
            """, ("project", project), ("chapter", chapter), ("outline", outline), ("owner", owner));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)) : null;
    }

    private async Task<Version?> ReadVersion(Guid chapter, Guid grant, Guid? request, Guid? versionId,
        IDbContextTransaction transaction,
        CancellationToken ct)
    {
        await using var command = Command(transaction, """
            SELECT id,grant_id,request_id,revision,parent_id,origin,content,content_sha,created_at
            FROM ms_author_collaboration_versions
            WHERE chapter_id=@chapter
                AND ((@request IS NULL AND grant_id=@grant AND (@version IS NULL OR id=@version)) OR request_id=@request)
            ORDER BY revision DESC LIMIT 1
            """, ("chapter", chapter), ("grant", grant), ("request", request), ("version", versionId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetString(5), reader.GetString(6),
            reader.GetString(7), reader.GetDateTime(8));
    }

    private NpgsqlCommand Command(IDbContextTransaction transaction, string sql, params (string Name, object? Value)[] args)
    {
        var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction());
        foreach (var (name, value) in args)
            if (value is not null) command.Parameters.AddWithValue(name, value);
            else command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Uuid) { Value = DBNull.Value });
        return command;
    }

    private static bool Valid(SaveVersion value)
    {
        if (value.GrantId == Guid.Empty || value.RequestId == Guid.Empty || value.ParentId == Guid.Empty ||
            value.Origin is not ("author" or "agent-assisted") ||
            string.IsNullOrWhiteSpace(value.Content) || value.Content.Contains('\0')) return false;
        try { return Utf8.GetByteCount(value.Content) <= 65_536; }
        catch (EncoderFallbackException) { return false; }
    }

    private ConflictObjectResult Held() => Conflict(ApiResponse<Manuscript>.Fail("协作稿授权、前稿或修订版本待核。"));
}
