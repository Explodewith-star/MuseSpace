using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Common;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>Creates a new private first-case workspace. This action cannot approve or start writing.</summary>
[ApiController]
[Authorize]
[Route("api/projects/prepare-first-case-v1")]
public sealed class FirstCaseProjectPreparationController(MuseSpaceDbContext db, IConfiguration configuration) : ControllerBase
{
    public const string FeatureSetting = "FirstCaseProjectPreparation:Enabled";
    public const string CreatedOutcome = "Created";
    public const string ExistingOutcome = "Existing";
    private const string OriginalProject = "原创主线";
    private const string FirstOutline = "首案大纲";

    public sealed record PreparationReceipt(int ContractVersion, Guid RequestId, Guid ProjectId, Guid BranchId,
        Guid OutlineId, string Outcome, bool GenerationDispatched);

    [HttpPost]
    public async Task<ActionResult<ApiResponse<PreparationReceipt>>> Prepare([FromBody] JsonElement request, CancellationToken ct)
    {
        // No generic project or draft-generation route is called, even with an unexpected request.
        if (!bool.TryParse(configuration[FeatureSetting], out var enabled) || !enabled)
            return NotFound(ApiResponse<PreparationReceipt>.Fail("首案准备未开放。"));
        if (!ProjectRequesterIdentity.TryRead(User, out var requester) || requester is not Guid ownerId)
            return Unauthorized(ApiResponse<PreparationReceipt>.Fail("请使用项目负责人的个人账号登录。"));
        if (!TryReadRequest(request, out var requestId, out var name))
            return UnprocessableEntity(ApiResponse<PreparationReceipt>.Fail("首案准备仅接受不重复的 requestId 和新项目名称；只创建空白原创项目。"));

        // Owner-scoped idempotency. No project, branch, outline, source, or approval can be supplied.
        var projectId = StableId("project", ownerId, requestId);
        var (branchId, outlineId) = PreparedOriginalIds(projectId);
        var receipt = new PreparationReceipt(1, requestId, projectId, branchId, outlineId, CreatedOutcome, false);

        var project = await db.StoryProjects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is not null)
            return await MatchesExistingAsync(project, ownerId, name, branchId, outlineId, ct)
                ? Ok(ApiResponse<PreparationReceipt>.Ok(receipt with { Outcome = ExistingOutcome }))
                : Conflict(ApiResponse<PreparationReceipt>.Fail("本次准备编号已经使用，或原首案结构已变化。未新建或改绑。"));

        var now = DateTime.UtcNow;
        project = new StoryProject
        {
            Id = projectId, UserId = ownerId, Name = name, OutlineType = OriginalProject, CreatedAt = now, UpdatedAt = now,
        };
        var branch = new OutlineChain
        {
            Id = branchId, StoryProjectId = projectId, Mode = GenerationMode.Original, Name = OriginalProject, CreatedAt = now,
        };
        var outline = new StoryOutline
        {
            Id = outlineId, StoryProjectId = projectId, ChainId = branchId, ChainIndex = 1, PreviousOutlineId = null,
            IsDefault = true, Mode = GenerationMode.Original, Name = FirstOutline, CreatedAt = now, UpdatedAt = now,
        };

        // Existing primary keys handle concurrent copies of the same action. Existing EF foreign keys order the inserts.
        // Use one relational SaveChanges, with its transaction; never create an orphan chain via two browser requests.
        db.AddRange(project, branch, outline);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(outline).State = EntityState.Detached;
            db.Entry(branch).State = EntityState.Detached;
            db.Entry(project).State = EntityState.Detached;
            var existing = await db.StoryProjects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, ct);
            if (existing is null) throw;
            if (!await MatchesExistingAsync(existing, ownerId, name, branchId, outlineId, ct))
                return Conflict(ApiResponse<PreparationReceipt>.Fail("本次准备编号与现有结构不匹配。未改绑。"));
            return Ok(ApiResponse<PreparationReceipt>.Ok(receipt with { Outcome = ExistingOutcome }));
        }
        return Ok(ApiResponse<PreparationReceipt>.Ok(receipt));
    }

    private async Task<bool> MatchesExistingAsync(StoryProject project, Guid ownerId, string name,
        Guid branchId, Guid outlineId, CancellationToken ct)
        => project.UserId == ownerId && project.OutlineType == OriginalProject && project.Name == name &&
           await db.OutlineChains.AsNoTracking().AnyAsync(b => b.Id == branchId && b.StoryProjectId == project.Id &&
               b.Mode == GenerationMode.Original, ct) &&
           await db.StoryOutlines.AsNoTracking().AnyAsync(o => o.Id == outlineId && o.StoryProjectId == project.Id &&
               o.ChainId == branchId && o.ChainIndex == 1 && o.Mode == GenerationMode.Original && o.IsDefault &&
               o.PreviousOutlineId == null && o.SourceNovelId == null && o.SourceRangeStart == null &&
               o.SourceRangeEnd == null && (o.BranchTopic == null || o.BranchTopic == "") &&
               (o.ContinuationAnchor == null || o.ContinuationAnchor == ""), ct);

    // Identifies preparation V1's empty Original structure, not an approval or a run ID.
    internal static (Guid BranchId, Guid OutlineId) PreparedOriginalIds(Guid projectId)
        => (StableId("branch", projectId), StableId("outline", projectId));

    private static Guid StableId(string role, Guid key, Guid? requestId = null)
    {
        // Versioned deterministic IDs are replay identifiers, not secrets or approval evidence.
        var bytes = SHA256.HashData(Encoding.ASCII.GetBytes(
            $"MuseSpace.FirstCasePreparation.v1/{role}/{key:D}/{requestId:D}"));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // application-defined UUID version 8
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes.AsSpan(0, 16), bigEndian: true);
    }

    private static bool TryReadRequest(JsonElement request, out Guid id, out string name)
    {
        id = Guid.Empty;
        name = "";
        if (request.ValueKind != JsonValueKind.Object) return false;
        var count = 0;
        foreach (var field in request.EnumerateObject())
        {
            if (++count > 2 || field.Value.ValueKind != JsonValueKind.String) return false;
            if (field.NameEquals("requestId") && id == Guid.Empty &&
                field.Value.TryGetGuid(out id) && id != Guid.Empty) continue;
            if (field.NameEquals("name") && name.Length == 0)
            {
                name = field.Value.GetString()!.Trim();
                if (name.Length is > 0 and <= 500 && !name.Any(char.IsControl)) continue;
            }
            return false;
        }
        return count == 2 && id != Guid.Empty && name.Length > 0;
    }
}
