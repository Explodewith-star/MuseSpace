using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Api.Controllers;

public sealed partial class ProtectedAuthorManuscriptController
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ReviewNotes(string? Characters, string? Causality, string? PriorContext, string? Suspense,
        string? Language, string? ReadingInterest, string? RevisionBasis);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SubmitReview(Guid GrantId, Guid VersionId, Guid RequestId, string? ContentSha256,
        string? BasisSha256, string? Decision, ReviewNotes? Notes);

    public sealed record ReviewRequestBinding(Guid GrantId, Guid VersionId, string ContentSha256, string BasisSha256);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ChooseVersion(Guid GrantId, Guid VersionId, Guid ReviewId, Guid RequestId,
        string? ContentSha256, string? BasisSha256);

    public sealed record Review(Guid Id, Guid VersionId, Guid RequestId, Guid ReviewerId, string ContentSha256,
        string BasisSha256, string Decision, ReviewNotes Notes, DateTime CreatedAt);

    public sealed record Adoption(Guid Id, Guid GrantId, Guid VersionId, Guid ReviewId, Guid RequestId,
        string ContentSha256, string BasisSha256, DateTime CreatedAt);

    [HttpGet("independent-review"), SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> ReadForReview(
        Guid projectId, Guid chapterId, CancellationToken ct) =>
        Run(projectId, chapterId, true, scope => ReadManuscript(scope), ct, FormalAccess.Review);

    [HttpPost("independent-review"), RequestSizeLimit(180_000), SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> RecordReview(
        Guid projectId, Guid chapterId, SubmitReview input, CancellationToken ct) =>
        Run(projectId, chapterId, true, scope => ReviewAsync(scope, input), ct, FormalAccess.Review);

    [HttpGet("independent-review/requests/{requestId:guid}"), SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> ReadReviewRequest(
        Guid projectId, Guid chapterId, Guid requestId, [FromQuery] ReviewRequestBinding binding, CancellationToken ct) =>
        Run<Manuscript>(projectId, chapterId, true, async scope =>
        {
            var version = await ReadVersion(scope, versionId: binding.VersionId);
            if (requestId == Guid.Empty || version is null ||
                !Matches(scope, version, binding.GrantId, binding.VersionId, binding.ContentSha256, binding.BasisSha256))
                return Held();
            var review = await ReadReview(scope, version.Id);
            if (review is not null)
            {
                if (review.RequestId != requestId || review.ReviewerId != scope.Actor ||
                    review.ContentSha256 != version.ContentSha256 || review.BasisSha256 != version.BasisSha256)
                    return Held();
            }
            else if ((await ReadVersion(scope))?.Id != version.Id || await ReadAdoption(scope) is not null)
            {
                return Held();
            }
            return Ok(ApiResponse<Manuscript>.Ok(new(scope.Grant.Id, version, review, null,
                ReviewEnabled: scope.ReviewEnabled)));
        }, ct, FormalAccess.Review);

    [HttpPost("adoptions"), RequestSizeLimit(4096), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> Adopt(
        Guid projectId, Guid chapterId, ChooseVersion input, CancellationToken ct) =>
        Run(projectId, chapterId, false, scope => AdoptAsync(scope, input), ct, FormalAccess.Adoption);

    [HttpGet("adoptions/requests/{requestId:guid}"), ProjectAccess, SkipLlmPreference]
    public Task<ActionResult<ApiResponse<Manuscript>>> ReadAdoptionRequest(
        Guid projectId, Guid chapterId, Guid requestId, CancellationToken ct) =>
        Run(projectId, chapterId, false, scope => RecoverAdoptionAsync(scope, requestId), ct, FormalAccess.Adoption);

    internal Task<ActionResult<ApiResponse<Manuscript>>> ReadForExport(Guid projectId, Guid chapterId, CancellationToken ct) =>
        Run<Manuscript>(projectId, chapterId, false, async scope =>
        {
            var adoption = await ReadAdoption(scope, requireOwner: true);
            if (adoption is null || (scope.RecoveryReadOnly && !BackupVerified(scope, adoption)))
                return Held();
            var version = await ReadVersion(scope);
            if (version is null || !Matches(scope, version, adoption.GrantId, adoption.VersionId,
                adoption.ContentSha256, adoption.BasisSha256) ||
                NativeFirstCaseApproval.TextSha(version.Content) != adoption.ContentSha256)
                return Held();
            var review = await ReadReview(scope, version.Id);
            if (review is not { Decision: "passed" } || review.Id != adoption.ReviewId ||
                review.ContentSha256 != version.ContentSha256 || review.BasisSha256 != version.BasisSha256 ||
                review.ReviewerId == scope.Owner)
                return Held();
            return Ok(ApiResponse<Manuscript>.Ok(new(scope.Grant.Id, version, review, adoption)));
        }, ct, FormalAccess.Owner);

    private async Task<ActionResult<ApiResponse<Manuscript>>> ReviewAsync(Scope scope, SubmitReview input)
    {
        if (input.RequestId == Guid.Empty || input.Decision is not ("passed" or "needs-revision") ||
            !ValidNotes(input.Notes))
            return BadRequest(ApiResponse<Manuscript>.Fail("请填写六项审读意见及修订依据。"));

        var version = await ReadVersion(scope);
        if (version is null || !Matches(scope, version, input.GrantId, input.VersionId, input.ContentSha256, input.BasisSha256))
            return Held();

        var prior = await ReadReview(scope, version.Id);
        if (prior is not null)
            return prior.RequestId == input.RequestId && prior.ReviewerId == scope.Actor &&
                prior.Decision == input.Decision && prior.Notes == input.Notes
                ? Ok(ApiResponse<Manuscript>.Ok(await Describe(scope, version)))
                : Held();
        if (await ReadAdoption(scope) is not null)
            return Held();

        var id = Guid.NewGuid();
        await using var insert = Command(scope.Transaction, """
            INSERT INTO ms_author_collaboration_reviews
                (id,grant_id,chapter_id,version_id,request_id,reviewer_id,content_sha,basis_sha,decision,notes)
            SELECT @id,g.id,g.chapter_id,@version,@request,m.user_id,@content,@basis,@decision,CAST(@notes AS jsonb)
            FROM ms_author_collaboration_grants g
            JOIN ms_author_collaboration_members m ON m.grant_id=g.id AND m.user_id=@actor
            WHERE g.id=@grant AND g.revoked_at IS NULL AND g.expires_at>clock_timestamp()
                AND m.role='reviewer' AND m.user_id<>g.owner_id
                AND m.revoked_at IS NULL AND m.expires_at>clock_timestamp()
                AND @permissionExpiry>clock_timestamp()
            RETURNING created_at
            """, ("id", id), ("grant", scope.Grant.Id), ("version", version.Id), ("request", input.RequestId),
            ("actor", scope.Actor), ("content", version.ContentSha256), ("basis", version.BasisSha256),
            ("decision", input.Decision), ("notes", JsonSerializer.Serialize(input.Notes, JsonSerializerOptions.Web)),
            ("permissionExpiry", OperationExpiry(scope)));
        if (await insert.ExecuteScalarAsync(scope.Ct) is not DateTime created)
            return Held();

        await scope.Transaction.CommitAsync(scope.Ct);
        return Ok(ApiResponse<Manuscript>.Ok(new(scope.Grant.Id, version,
            new(id, version.Id, input.RequestId, scope.Actor, version.ContentSha256, version.BasisSha256,
                input.Decision!, input.Notes!, created), null, ReviewEnabled: scope.ReviewEnabled)));
    }

    private async Task<ActionResult<ApiResponse<Manuscript>>> AdoptAsync(Scope scope, ChooseVersion input)
    {
        if (input.RequestId == Guid.Empty || input.ReviewId == Guid.Empty)
            return BadRequest(ApiResponse<Manuscript>.Fail("请确认需要采用的审读版本。"));
        var version = await ReadVersion(scope);
        if (version is null || !Matches(scope, version, input.GrantId, input.VersionId, input.ContentSha256, input.BasisSha256))
            return Held();
        var review = await ReadReview(scope, version.Id);
        if (review is null || review.Id != input.ReviewId || !await CanChoose(scope, version, review))
            return Held();

        var prior = await ReadAdoption(scope);
        if (prior is not null)
            return prior.RequestId == input.RequestId && prior.GrantId == scope.Grant.Id &&
                prior.VersionId == version.Id && prior.ReviewId == review.Id
                ? Ok(ApiResponse<Manuscript>.Ok(new(scope.Grant.Id, version, review, prior, ReviewEnabled: scope.ReviewEnabled)))
                : Held();

        var id = Guid.NewGuid();
        await using var insert = Command(scope.Transaction, """
            INSERT INTO ms_author_collaboration_adoptions
                (id,grant_id,chapter_id,version_id,review_id,request_id,owner_id,content_sha,basis_sha)
            SELECT @id,g.id,g.chapter_id,@version,@review,@request,g.owner_id,@content,@basis
            FROM ms_author_collaboration_grants g
            JOIN ms_author_collaboration_members m ON m.grant_id=g.id AND m.user_id=@reviewer
            WHERE g.id=@grant AND g.owner_id=@actor AND g.revoked_at IS NULL AND g.expires_at>clock_timestamp()
                AND m.role='reviewer' AND m.user_id<>g.owner_id
                AND m.revoked_at IS NULL AND m.expires_at>clock_timestamp()
                AND @permissionExpiry>clock_timestamp()
            RETURNING created_at
            """, ("id", id), ("grant", scope.Grant.Id), ("version", version.Id), ("review", review.Id),
            ("request", input.RequestId), ("actor", scope.Actor), ("reviewer", review.ReviewerId),
            ("content", version.ContentSha256), ("basis", version.BasisSha256),
            ("permissionExpiry", OperationExpiry(scope, adopting: true)));
        if (await insert.ExecuteScalarAsync(scope.Ct) is not DateTime created)
            return Held();

        await scope.Transaction.CommitAsync(scope.Ct);
        return Ok(ApiResponse<Manuscript>.Ok(new(scope.Grant.Id, version, review,
            new(id, scope.Grant.Id, version.Id, review.Id, input.RequestId,
                version.ContentSha256, version.BasisSha256, created), ReviewEnabled: scope.ReviewEnabled)));
    }

    private async Task<ActionResult<ApiResponse<Manuscript>>> RecoverAdoptionAsync(Scope scope, Guid requestId)
    {
        var adoption = await ReadAdoption(scope);
        if (adoption is null || adoption.RequestId != requestId || adoption.GrantId != scope.Grant.Id)
            return NotFound(ApiResponse<Manuscript>.Fail("未找到当前授权下的采用请求。"));
        var version = await ReadVersion(scope);
        if (version is null ||
            !Matches(scope, version, adoption.GrantId, adoption.VersionId, adoption.ContentSha256, adoption.BasisSha256))
            return Held();
        var review = await ReadReview(scope, version.Id);
        if (review is null || review.Id != adoption.ReviewId || !await CanChoose(scope, version, review))
            return Held();
        return Ok(ApiResponse<Manuscript>.Ok(new(scope.Grant.Id, version, review, adoption,
            ReviewEnabled: scope.ReviewEnabled)));
    }

    private async Task<Manuscript> Describe(Scope scope, Version? version)
    {
        if (version is null)
            return new(scope.Grant.Id, null, null, null, SaveOnly: scope.ReviewEnabled == false,
                ReviewEnabled: scope.ReviewEnabled);

        var review = await ReadReview(scope, version.Id);
        var adoption = await ReadAdoption(scope);
        var canAdopt = !scope.RecoveryReadOnly && adoption is null && scope.Actor == scope.Owner && review is not null &&
            (await ReadVersion(scope))?.Id == version.Id && await CanChoose(scope, version, review);
        var selected = adoption?.VersionId == version.Id ? adoption : null;
        return new(scope.Grant.Id, version, review, selected, canAdopt,
            SaveOnly: scope.ReviewEnabled == false && review is null && adoption is null,
            ReviewEnabled: scope.ReviewEnabled, BackupVerified: selected is not null && BackupVerified(scope, selected));
    }

    private bool BackupVerified(Scope scope, Adoption adoption) => scope.RecoveryReadOnly &&
        ProtectedAuthorAdmission.MatchesVerifiedBackup(configuration, scope.Grant.Id, adoption.VersionId, adoption.Id,
            adoption.ContentSha256);

    private async Task<bool> CanChoose(Scope scope, Version version, Review review)
    {
        if (review.Decision != "passed" || review.ContentSha256 != version.ContentSha256 ||
            review.BasisSha256 != version.BasisSha256 || version.BasisSha256 != scope.Grant.BasisSha256)
            return false;
        if (scope.Formal is not null && (scope.FormalAdoption is not { } authorization ||
            authorization.VersionId != version.Id || authorization.ReviewId != review.Id ||
            authorization.ContentSha256 != version.ContentSha256 || scope.FormalReview?.ReviewerId != review.ReviewerId ||
            OperationExpiry(scope, adopting: true) <= DateTimeOffset.UtcNow))
            return false;
        return await ActiveReviewer(scope, review.ReviewerId);
    }

    private static DateTimeOffset OperationExpiry(Scope scope, bool adopting = false)
    {
        var expiry = scope.Formal?.ExpiresUtc ?? DateTimeOffset.MaxValue;
        if (scope.FormalReview is { } review && review.ExpiresUtc < expiry)
            expiry = review.ExpiresUtc;
        if (adopting && scope.FormalAdoption is { } adoption && adoption.ExpiresUtc < expiry)
            expiry = adoption.ExpiresUtc;
        return expiry;
    }

    private async Task<bool> ActiveReviewer(Scope scope, Guid reviewer)
    {
        if (reviewer == scope.Owner)
            return false;

        const string memberQuery = """
            SELECT true FROM ms_author_collaboration_members
            WHERE grant_id=@grant AND user_id=@reviewer AND role='reviewer'
                AND revoked_at IS NULL AND expires_at>clock_timestamp()
            """;
        await using var member = Command(scope.Transaction, scope.RecoveryReadOnly ? memberQuery : memberQuery + "\nFOR SHARE",
            ("grant", scope.Grant.Id), ("reviewer", reviewer));
        return await member.ExecuteScalarAsync(scope.Ct) is true;
    }

    private async Task<Review?> ReadReview(Scope scope, Guid version)
    {
        await using var command = Command(scope.Transaction, """
            SELECT id,request_id,reviewer_id,content_sha,basis_sha,decision,notes::text,created_at
            FROM ms_author_collaboration_reviews WHERE grant_id=@grant AND version_id=@version
            """, ("grant", scope.Grant.Id), ("version", version));
        await using var reader = await command.ExecuteReaderAsync(scope.Ct);
        if (!await reader.ReadAsync(scope.Ct) ||
            JsonSerializer.Deserialize<ReviewNotes>(reader.GetString(6), JsonSerializerOptions.Web) is not { } notes ||
            !ValidNotes(notes))
            return null;

        return new(reader.GetGuid(0), version, reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), notes, reader.GetDateTime(7));
    }

    private async Task<Adoption?> ReadAdoption(Scope scope, bool requireOwner = false)
    {
        await using var command = Command(scope.Transaction, """
            SELECT id,grant_id,version_id,review_id,request_id,content_sha,basis_sha,created_at
            FROM ms_author_collaboration_adoptions WHERE chapter_id=@chapter AND (NOT @requireOwner OR owner_id=@owner)
            """, ("chapter", scope.Chapter), ("requireOwner", requireOwner), ("owner", scope.Owner));
        await using var reader = await command.ExecuteReaderAsync(scope.Ct);
        return await reader.ReadAsync(scope.Ct)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4),
                reader.GetString(5), reader.GetString(6), reader.GetDateTime(7))
            : null;
    }

    private static bool Matches(Scope scope, Version version, Guid grantId, Guid versionId, string? content, string? basis) =>
        scope.Grant.Id == grantId && version.Id == versionId && version.ContentSha256 == content &&
        version.BasisSha256 == basis && version.BasisSha256 == scope.Grant.BasisSha256;

    private static bool ValidNotes(ReviewNotes? notes)
    {
        if (notes is null) return false;
        try
        {
            return new[] { notes.Characters, notes.Causality, notes.PriorContext, notes.Suspense, notes.Language,
                notes.ReadingInterest, notes.RevisionBasis }.All(text =>
                    !string.IsNullOrWhiteSpace(text) && !text.Contains('\0') && Utf8.GetByteCount(text) <= 4_000);
        }
        catch (EncoderFallbackException) { return false; }
    }
}
