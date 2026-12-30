using System.Data;
using System.Text;
using System.Text.Json;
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

[ApiController, Authorize(Roles = "User")]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/protected-author-manuscript-v1")]
public sealed partial class ProtectedAuthorManuscriptController(
    MuseSpaceDbContext db, IConfiguration configuration, IWebHostEnvironment host) : ControllerBase
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record LocalRevision(Guid ReviewId, string ContentSha256, string BasisSha256,
        string Before, string Original, string After, string Replacement);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SaveVersion(Guid GrantId, Guid RequestId, Guid? ParentId, string? Origin, string? Content,
        LocalRevision? Revision = null);

    public sealed record Version(Guid Id, Guid GrantId, Guid RequestId, int Revision, Guid? ParentId,
        string Origin, string Content, string ContentSha256, string BasisSha256, DateTime CreatedAt);

    public sealed record Manuscript(Guid GrantId, Version? Version, Review? Review, Adoption? Adoption, bool CanAdopt = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SaveOnly = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ReviewEnabled = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool BackupVerified = false);

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private enum FormalAccess { None, Owner, Review, Adoption }

    [HttpGet, ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> Read(Guid projectId, Guid chapterId, CancellationToken ct) =>
        Run(projectId, chapterId, false, scope => ReadManuscript(scope), ct, FormalAccess.Owner);

    [HttpGet("versions/{versionId:guid}"), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> ReadExact(
        Guid projectId, Guid chapterId, Guid versionId, CancellationToken ct) =>
        Run(projectId, chapterId, false, scope => ReadManuscript(scope, versionId: versionId), ct, FormalAccess.Owner);

    [HttpGet("requests/{requestId:guid}"), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> ReadRequest(Guid projectId, Guid chapterId, Guid requestId,
        CancellationToken ct) =>
        Run(projectId, chapterId, false, scope => ReadManuscript(scope, requestId: requestId), ct, FormalAccess.Owner);

    [HttpPost("versions"), RequestSizeLimit(400_000), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> Save(
        Guid projectId, Guid chapterId, SaveVersion input, CancellationToken ct) =>
        Run(projectId, chapterId, false, scope => SaveVersionAsync(scope, input), ct, FormalAccess.Owner);

    private async Task<ActionResult<ApiResponse<T>>> Run<T>(
        Guid project, Guid chapter, bool reviewerAccess,
        Func<Scope, Task<ActionResult<ApiResponse<T>>>> action, CancellationToken ct, FormalAccess accessMode = FormalAccess.None)
    {
        Response.Headers.CacheControl = "no-store";
        var formal = accessMode != FormalAccess.None ? ProtectedAuthorAdmission.Read(configuration, host.EnvironmentName) : null;
        if (formal is null && !ProtectedAuthorFixture.IsEnabled(configuration, host.EnvironmentName))
            return NotFound(ApiResponse<T>.Fail("协作稿入口未开放。"));
        if (!ProjectRequesterIdentity.TryRead(User, out var person) || person is not Guid actor)
            return Unauthorized(ApiResponse<T>.Fail("需要已授权的个人账号。"));
        var formalReview = formal is null ? null : ProtectedAuthorAdmission.ReadReview(configuration, formal);
        var formalAdoption = formal is null ? null : ProtectedAuthorAdmission.ReadAdoption(configuration, formal);
        var recoveryReadOnly = formal is not null && ProtectedAuthorAdmission.RecoveryReadOnly(configuration);
        if (formal is not null && (formal.ProjectId != project || formal.ChapterId != chapter ||
            (reviewerAccess ? formalReview?.ReviewerId != actor : formal.OwnerId != actor) ||
            accessMode == FormalAccess.Adoption && (formalReview is null || formalAdoption is null)))
            return NotFound(ApiResponse<T>.Fail("未找到当前操作获准的协作稿。"));

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                recoveryReadOnly ? IsolationLevel.RepeatableRead : IsolationLevel.ReadCommitted, ct);
            if (recoveryReadOnly)
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'; SET LOCAL statement_timeout='15s'", ct);
            var owner = actor;
            if (reviewerAccess)
            {
                await using var access = Command(transaction, """
                    SELECT g.owner_id FROM ms_author_collaboration_grants g
                    JOIN ms_author_collaboration_members m ON m.grant_id=g.id
                    WHERE g.project_id=@project AND g.chapter_id=@chapter AND g.owner_id<>@actor
                        AND g.revoked_at IS NULL AND g.expires_at>clock_timestamp()
                        AND m.user_id=@actor AND m.role='reviewer'
                        AND m.revoked_at IS NULL AND m.expires_at>clock_timestamp()
                    """, ("project", project), ("chapter", chapter), ("actor", actor));
                if (await access.ExecuteScalarAsync(ct) is not Guid projectOwner)
                    return NotFound(ApiResponse<T>.Fail("未找到获准审读的协作稿。"));
                owner = projectOwner;
            }
            if (!recoveryReadOnly)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT 1 FROM story_projects WHERE "Id"={project} AND "UserId"={owner} FOR UPDATE
                    """, ct);
            // The scope lookup under the project lock confirms ownership and the prepared original outline.
            var target = await NativeFirstCaseScope.ReadAsync(db, configuration, owner, project, chapter, ct);
            if (target is null || target.Chapter.Number != 2)
                return NotFound(ApiResponse<T>.Fail("未找到受保护章节。"));

            if (!recoveryReadOnly)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT 1 FROM story_outlines WHERE "Id"={target.OutlineId} FOR SHARE
                    """, ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT 1 FROM chapters WHERE "StoryOutlineId"={target.OutlineId}
                        AND "StoryProjectId"={project} AND "Number" IN (1,2) ORDER BY "Number" FOR SHARE
                    """, ct);
            }
            var grant = await ReadGrant(project, chapter, target.OutlineId, owner, transaction, recoveryReadOnly, ct);
            if (grant is null ||
                formal is not null && (formal.OwnerId != owner || formal.OutlineId != target.OutlineId || formal.GrantId != grant.Id ||
                    formal.BasisSha256 != grant.BasisSha256 || formal.ExpiresUtc <= DateTimeOffset.UtcNow) ||
                await StagedDerivedPublication.ReadRoleSelectionIdAsync(db, owner, project, target.OutlineId,
                    grant.PreviousChapter, ct) != grant.Selection)
                return Conflict(ApiResponse<T>.Fail("协作稿授权、前稿或修订版本待核。"));
            var scope = new Scope(chapter, owner, actor, grant, transaction, ct, formal, formalReview, formalAdoption,
                recoveryReadOnly);
            if (reviewerAccess && (formalReview?.ExpiresUtc <= DateTimeOffset.UtcNow || !await ActiveReviewer(scope, actor)))
                return Conflict(ApiResponse<T>.Fail("协作稿授权、前稿或修订版本待核。"));
            return await action(scope);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is PostgresException or LocalDotHoldException or JsonException or IOException)
        {
            return Conflict(ApiResponse<T>.Fail("协作稿授权、前稿或修订版本待核。"));
        }
    }

    private sealed record Grant(Guid Id, Guid PreviousChapter, Guid Selection, string BasisSha256);

    private sealed record Scope(Guid Chapter, Guid Owner, Guid Actor, Grant Grant,
        IDbContextTransaction Transaction, CancellationToken Ct, ProtectedAuthorAdmission.Grant? Formal,
        ProtectedAuthorAdmission.ReviewGrant? FormalReview, ProtectedAuthorAdmission.AdoptionGrant? FormalAdoption,
        bool RecoveryReadOnly)
    {
        public bool? ReviewEnabled => Formal is null ? null : FormalReview is not null;
    }

    private async Task<ActionResult<ApiResponse<Manuscript>>> ReadManuscript(
        Scope scope, Guid? versionId = null, Guid? requestId = null)
    {
        var version = await ReadVersion(scope, requestId, versionId);
        if ((versionId is not null || requestId is not null) && (version is null || version.GrantId != scope.Grant.Id))
            return NotFound(ApiResponse<Manuscript>.Fail("未找到当前授权下的协作稿版本。"));
        if (version is not null && version.BasisSha256 != scope.Grant.BasisSha256)
            return Held();
        return Ok(ApiResponse<Manuscript>.Ok(await Describe(scope, version)));
    }

    private async Task<ActionResult<ApiResponse<Manuscript>>> SaveVersionAsync(Scope scope, SaveVersion input)
    {
        if (!Valid(input))
            return BadRequest(ApiResponse<Manuscript>.Fail("协作稿版本参数无效。"));
        var grant = scope.Grant;
        if (input.GrantId != grant.Id || (input.Revision is { } local && !await MatchesRevision(scope, input, local)))
            return Held();
        var prior = await ReadVersion(scope, requestId: input.RequestId);
        if (prior is not null)
            return prior.GrantId == grant.Id && prior.BasisSha256 == grant.BasisSha256 &&
                prior.ParentId == input.ParentId && prior.Origin == input.Origin && prior.Content == input.Content
                ? Ok(ApiResponse<Manuscript>.Ok(await Describe(scope, prior)))
                : Held();

        var latest = await ReadVersion(scope);
        if (latest?.Id != input.ParentId || latest is not null && latest.BasisSha256 != grant.BasisSha256 ||
            await ReadAdoption(scope) is not null)
            return Held();

        var id = Guid.NewGuid();
        var revision = (latest?.Revision ?? 0) + 1;
        var sha = NativeFirstCaseApproval.TextSha(input.Content!);
        await using var insert = Command(scope.Transaction, """
            INSERT INTO ms_author_collaboration_versions
                (id,grant_id,chapter_id,request_id,revision,parent_id,origin,content,content_sha,basis_sha)
            SELECT @id,g.id,g.chapter_id,@request,@revision,@parent,@origin,@content,@sha,@basis
            FROM ms_author_collaboration_grants g
            WHERE g.id=@grant AND g.revoked_at IS NULL AND g.expires_at>clock_timestamp()
                AND @admissionExpiry>clock_timestamp()
            RETURNING created_at
            """, ("id", id), ("grant", grant.Id), ("request", input.RequestId), ("revision", revision),
            ("parent", input.ParentId), ("origin", input.Origin), ("content", input.Content), ("sha", sha),
            ("basis", grant.BasisSha256), ("admissionExpiry", scope.Formal?.ExpiresUtc ?? DateTimeOffset.MaxValue));
        if (await insert.ExecuteScalarAsync(scope.Ct) is not DateTime created)
            return Held();
        await scope.Transaction.CommitAsync(scope.Ct);
        return Ok(ApiResponse<Manuscript>.Ok(new(grant.Id,
            new(id, grant.Id, input.RequestId, revision, input.ParentId, input.Origin!, input.Content!, sha,
                grant.BasisSha256, created), null, null, SaveOnly: scope.ReviewEnabled == false,
            ReviewEnabled: scope.ReviewEnabled)));
    }

    private async Task<bool> MatchesRevision(Scope scope, SaveVersion input, LocalRevision revision)
    {
        if (input.ParentId is not Guid parentId || revision is not
            { Before.Length: <= 2048, Original.Length: > 0 and <= 2048, After.Length: <= 2048,
                Replacement.Length: <= 2048 } || revision.Replacement == revision.Original)
            return false;
        var parent = await ReadVersion(scope, versionId: parentId);
        if (parent is null || !Matches(scope, parent, input.GrantId, parentId, revision.ContentSha256, revision.BasisSha256))
            return false;
        var review = await ReadReview(scope, parentId);
        if (review is null || review.Id != revision.ReviewId || review.ContentSha256 != parent.ContentSha256 ||
            review.BasisSha256 != parent.BasisSha256 || !await ActiveReviewer(scope, review.ReviewerId))
            return false;
        var quote = revision.Before + revision.Original + revision.After;
        var start = parent.Content.IndexOf(quote, StringComparison.Ordinal);
        if (start < 0 || parent.Content.IndexOf(quote, start + 1, StringComparison.Ordinal) >= 0)
            return false;
        var offset = start + revision.Before.Length;
        return input.Content == parent.Content[..offset] + revision.Replacement + parent.Content[(offset + revision.Original.Length)..];
    }

    private async Task<Grant?> ReadGrant(Guid project, Guid chapter, Guid outline, Guid owner,
        IDbContextTransaction transaction, bool recoveryReadOnly, CancellationToken ct)
    {
        const string grantQuery = """
            SELECT g.id,g.previous_chapter_id,g.previous_selection_id,
                encode(sha256(convert_to(jsonb_build_array(
                    g.id,g.owner_id,g.project_id,g.outline_id,extract(epoch FROM g.outline_updated_at),
                    g.chapter_id,g.chapter_version,g.previous_chapter_id,g.previous_version,
                    g.previous_selection_id,g.previous_sha,g.source_ids,g.source_versions,g.source_sha256
                )::text,'UTF8')),'hex')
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
            """;
        await using var command = Command(transaction, recoveryReadOnly ? grantQuery : grantQuery + "\nFOR UPDATE OF g",
            ("project", project), ("chapter", chapter), ("outline", outline), ("owner", owner));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3))
            : null;
    }

    private async Task<Version?> ReadVersion(Scope scope, Guid? requestId = null, Guid? versionId = null)
    {
        await using var command = Command(scope.Transaction, """
            SELECT id,grant_id,request_id,revision,parent_id,origin,content,content_sha,basis_sha,created_at
            FROM ms_author_collaboration_versions
            WHERE chapter_id=@chapter
                AND ((@request IS NULL AND grant_id=@grant AND (@version IS NULL OR id=@version)) OR request_id=@request)
            ORDER BY revision DESC LIMIT 1
            """, ("chapter", scope.Chapter), ("grant", scope.Grant.Id), ("request", requestId), ("version", versionId));
        await using var reader = await command.ExecuteReaderAsync(scope.Ct);
        if (!await reader.ReadAsync(scope.Ct)) return null;
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetString(5), reader.GetString(6),
            reader.GetString(7), reader.GetString(8), reader.GetDateTime(9));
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
