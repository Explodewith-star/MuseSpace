using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>A single, separately pinned server approval. There is no upload/request-driven trust path.</summary>
public sealed class ApprovedBlankFirstChapter
{
    private const int MaxBytes = 32_768;
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Source(Guid Id, int Version, string Text, string Sha256);
    private sealed record Approval(
        int Schema, string Scope, Guid ManifestId, Guid RunId, Guid TaskId, Guid RequestId, Guid OwnerId,
        Guid ProjectId, Guid BranchId, Guid OutlineId, Guid ChapterId, int ChainIndex, long OutlineVersionTicks,
        uint ChapterVersion, Source? Outline, Source? Plan, Source Chapter);

    private readonly Approval _approval;
    private ApprovedBlankFirstChapter(Approval approval, string digest) => (_approval, Sha256) = (approval, digest);

    public string Sha256 { get; }
    public Guid TaskId => _approval.TaskId;
    public Guid RunId => _approval.RunId;
    public Guid RequestId => _approval.RequestId;
    public Guid ProjectId => _approval.ProjectId;
    public Guid BranchId => _approval.BranchId;
    public Guid ChapterId => _approval.ChapterId;
    public Guid OutlineId => _approval.OutlineId;
    public uint ChapterVersion => _approval.ChapterVersion;
    internal bool IsOriginalDraftTrial => _approval.Scope == "BlankOriginalFirstDraftOneSend";
    internal string OriginalDraftTrialText => IsOriginalDraftTrial ? _approval.Chapter.Text
        : throw new InvalidOperationException("Original-only execution requires its separately approved material.");

    // The reviewed read-only mount and its separate trusted pin are operator-owned. Configuration
    // is deliberately not accepted from public DTOs, queue args, database source text or upload paths.
    public static ApprovedBlankFirstChapter? ReadConfigured() => ReadConfigured(out _);

    // The boolean lets owner-only technical status distinguish missing vs. unavailable settings
    // without revealing either configuration value.
    public static ApprovedBlankFirstChapter? ReadConfigured(out bool materialConfigured)
        => ReadConfiguredCore(originalDraftTrial: false, out materialConfigured);

    internal static ApprovedBlankFirstChapter? ReadConfiguredForOriginalDraft()
        => ReadConfiguredForOriginalDraft(out _);

    public static ApprovedBlankFirstChapter? ReadConfiguredForOriginalDraft(out bool materialConfigured)
        => ReadConfiguredCore(originalDraftTrial: true, out materialConfigured);

    private static ApprovedBlankFirstChapter? ReadConfiguredCore(bool originalDraftTrial, out bool materialConfigured)
    {
        var path = Environment.GetEnvironmentVariable(originalDraftTrial
            ? "MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_MANIFEST" : "MUSESPACE_APPROVED_CH1_MANIFEST");
        var trusted = Environment.GetEnvironmentVariable(originalDraftTrial
            ? "MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_SHA256" : "MUSESPACE_APPROVED_CH1_SHA256");
        materialConfigured = path is not null || trusted is not null;
        if (path is not { Length: > 0 } || !Path.IsPathFullyQualified(path) || !IsDigest(trusted))
            return null;
        try
        {
            using var f = File.OpenRead(path);
            if (f.Length is < 1 or > MaxBytes) return null;
            var bytes = new byte[(int)f.Length];
            f.ReadExactly(bytes);
            return f.ReadByte() == -1 ? ParseTrustedManifest(bytes, trusted!, originalDraftTrial) : null;
        }
        // A bad fixture/credential is unavailable; never log its path or text.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal static ApprovedBlankFirstChapter? ParseTrustedManifest(ReadOnlyMemory<byte> bytes, string trusted,
        bool originalDraftTrial)
    {
        if (bytes.Length is < 1 or > MaxBytes || !MatchesDigest(bytes.Span, trusted)) return null;
        try
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            if (!UniqueKeys(json.RootElement)) return null;
            var manifest = json.RootElement.Deserialize<Approval>(ManifestJson);
            if (manifest is not { Schema: 1, ChainIndex: > 0,
                    OutlineVersionTicks: > 0 and <= 3155378975999999999L, ChapterVersion: > 0 } ||
                manifest.Scope != (originalDraftTrial ? "BlankOriginalFirstDraftOneSend" : "BlankOriginalFirstChapterWriterOnly"))
                return null;
            Guid[] ids = [manifest.ManifestId, manifest.RunId, manifest.TaskId, manifest.RequestId,
                manifest.OwnerId, manifest.ProjectId, manifest.BranchId, manifest.OutlineId, manifest.ChapterId];
            if (ids.Contains(Guid.Empty) || !ValidSource(manifest.Chapter) || manifest.Chapter.Id != manifest.ChapterId)
                return null;
            // This purpose authorizes a single writer source, never a plan, outline prose, or ancestor body.
            if (originalDraftTrial)
            {
                if (manifest.Outline is not null || manifest.Plan is not null) return null;
            }
            else if (!ValidSource(manifest.Outline) || !ValidSource(manifest.Plan) ||
                     manifest.Outline!.Id != manifest.OutlineId || manifest.Plan!.Id == manifest.OutlineId ||
                     manifest.Plan.Id == manifest.ChapterId)
                return null;
            return new(manifest, trusted);
        }
        catch (JsonException) { return null; }
    }

    public bool TargetsMaterialStatus(Guid owner, Guid project, Guid branch, Guid outline, Guid chapter)
        => owner == _approval.OwnerId && project == ProjectId && branch == BranchId &&
           outline == OutlineId && chapter == ChapterId;

    public bool MaterialVersionsMatch(int chainIndex, DateTime outlineVersion, uint chapterVersion)
        => chainIndex == _approval.ChainIndex && outlineVersion.Kind == DateTimeKind.Utc &&
           outlineVersion.Ticks == _approval.OutlineVersionTicks && chapterVersion == ChapterVersion;

    public bool MatchesAdmission(Guid? who, Guid project, Guid chapter, Guid request)
        => who == _approval.OwnerId && project == ProjectId && chapter == ChapterId && request == RequestId;

    public bool MatchesTask(BackgroundTaskRecord task, Guid run, string digest)
        => run == RunId && string.Equals(digest, Sha256, StringComparison.Ordinal)
           && task.Id == TaskId && task.StoryProjectId == ProjectId && task.ChapterId == ChapterId
           && task.UserId == _approval.OwnerId && task.RequestId == RequestId &&
           task.ChapterVersion == ChapterVersion && task.TaskType == (IsOriginalDraftTrial
               ? BackgroundTaskType.ApprovedBlankOriginalDraft : BackgroundTaskType.ApprovedBlankChapterDraft);

    public static bool IsStartable(BackgroundTaskRecord task, DateTime utcNow)
        => task.TaskType == BackgroundTaskType.ApprovedBlankChapterDraft && task.Status == BackgroundTaskStatus.Pending
           && task.CreatedAt <= utcNow && task.CreatedAt > utcNow - ChapterDraftTracker.QueueTimeout;

    public async Task<bool> StillFreshForTaskAsync(ChapterDraftTracker tasks, MuseSpaceDbContext db, CancellationToken ct)
    {
        var fresh = IsOriginalDraftTrial ? ReadConfiguredForOriginalDraft() : ReadConfigured();
        if (fresh is null || fresh.Sha256 != Sha256 || fresh.RunId != RunId || fresh.TaskId != TaskId) return false;
        var current = await tasks.FindAsync(ProjectId, ChapterId, TaskId, ct);
        var now = DateTime.UtcNow;
        return current is { Status: BackgroundTaskStatus.Running, StartedAt: { } started } &&
            started <= now && started > now - ChapterDraftTracker.RunTimeout &&
            fresh.MatchesTask(current, RunId, Sha256) && await fresh.TargetMatchesAsync(db, ct);
    }

    /// <summary>Validate ownership and relations without hydrating any generic text, context or history.</summary>
    public async Task<bool> TargetMatchesAsync(MuseSpaceDbContext db, CancellationToken ct)
    {
        var owner = await db.StoryProjects.AsNoTracking().AnyAsync(
            p => p.Id == ProjectId && p.UserId == _approval.OwnerId, ct);
        if (!owner || !await db.OutlineChains.AsNoTracking().AnyAsync(
            b => b.Id == _approval.BranchId && b.StoryProjectId == ProjectId && b.Mode == GenerationMode.Original, ct))
            return false;
        var version = new DateTime(_approval.OutlineVersionTicks, DateTimeKind.Utc);
        var outline = await db.StoryOutlines.AsNoTracking().AnyAsync(o => o.Id == OutlineId &&
            o.StoryProjectId == ProjectId && o.ChainId == _approval.BranchId &&
            o.ChainIndex == _approval.ChainIndex && o.UpdatedAt == version && o.Mode == GenerationMode.Original &&
            o.SourceNovelId == null && o.SourceRangeStart == null && o.SourceRangeEnd == null &&
            (o.BranchTopic == null || o.BranchTopic == "") &&
            (o.ContinuationAnchor == null || o.ContinuationAnchor == "") &&
            (!IsOriginalDraftTrial || o.PreviousOutlineId == null), ct);
        return outline && await db.Chapters.AsNoTracking().AnyAsync(c => c.Id == ChapterId &&
            c.StoryProjectId == ProjectId && c.StoryOutlineId == OutlineId &&
            c.Number == 1 && c.Version == ChapterVersion &&
            (!IsOriginalDraftTrial || c.Status == ChapterStatus.Planned &&
                (c.DraftText == null || c.DraftText == "") && (c.FinalText == null || c.FinalText == "") &&
                (c.DraftSummary == null || c.DraftSummary == "")), ct);
    }

    public Chapter TaskChapter() => new()
    {
        Id = ChapterId, StoryProjectId = ProjectId, StoryOutlineId = OutlineId, Number = 1, Version = ChapterVersion,
    };

    public ChapterContract WriterContract()
    {
        if (IsOriginalDraftTrial) throw new InvalidOperationException("Original-only approval cannot enter the full chapter pipeline.");
        var ch = TaskChapter();
        ch.Goal = _approval.Outline!.Text;
        ch.Summary = _approval.Plan!.Text;
        ch.MustIncludePoints = [_approval.Chapter.Text];
        var outline = new StoryOutline { Id = OutlineId, StoryProjectId = ProjectId, Mode = GenerationMode.Original };
        return ContractBuilder.Build(ProjectId, ch, outline, [ch], options: null,
            continuitySourcePolicy: ChapterContract.BlankFirstChapter);
    }

    private static bool UniqueKeys(JsonElement value)
    {
        // Manifest schema has only objects/scalars. Arrays (including nested malformed input) are not admitted.
        if (value.ValueKind != JsonValueKind.Object) return value.ValueKind != JsonValueKind.Array;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => seen.Add(p.Name) && UniqueKeys(p.Value));
    }

    private static bool IsDigest(string? hex)
        => hex is { Length: 64 } && hex.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool MatchesDigest(ReadOnlySpan<byte> data, string digest)
        => IsDigest(digest) && CryptographicOperations.FixedTimeEquals(SHA256.HashData(data), Convert.FromHexString(digest));

    private static bool ValidSource(Source? source)
        => source is { Id: var id, Version: > 0, Text.Length: > 0 and <= 4096 } && id != Guid.Empty
           && !string.IsNullOrWhiteSpace(source.Text) && MatchesDigest(Encoding.UTF8.GetBytes(source.Text), source.Sha256);
}
