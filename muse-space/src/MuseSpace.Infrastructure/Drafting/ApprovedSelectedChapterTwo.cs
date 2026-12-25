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

/// <summary>Server-pinned, one-shot selection for Chapter 2 of the same approved first-case run.</summary>
public sealed class ApprovedSelectedChapterTwo
{
    private const int MaxManifestBytes = 16_384;
    private const int MaxSelectedTextBytes = 32_768;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Named = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Selection(int Schema, string Scope, Guid RunId, Guid OwnerId, Guid ProjectId, Guid BranchId,
        Guid OutlineId, long OutlineVersionUtcTicks, int ChainIndex, Guid SourceChapterId, Guid SourceTaskId, uint SourceRevision, string SourceTextSha256,
        string SourceApprovalSha256, Guid TargetChapterId, uint TargetRevision, Guid TargetTaskId, Guid RequestId,
        long ExpiresAtUtcTicks, string Goal, string Summary, string Point);

    public sealed record VerifiedInput(string Text, ChapterContinuationSource Source);
    private readonly Selection _selection;
    private ApprovedSelectedChapterTwo(Selection selection, string sha) => (_selection, Sha256) = (selection, sha);

    public string Sha256 { get; }
    public Guid TaskId => _selection.TargetTaskId;
    public Guid RunId => _selection.RunId;
    public Guid ProjectId => _selection.ProjectId;
    public Guid OutlineId => _selection.OutlineId;
    public Guid ChapterId => _selection.TargetChapterId;
    public uint ChapterVersion => _selection.TargetRevision;
    private bool IsCurrent() => DateTime.UtcNow.Ticks < _selection.ExpiresAtUtcTicks;

    // Only the operator provisioned path and separate pin are a trust source.
    public static ApprovedSelectedChapterTwo? ReadConfigured()
    {
        var path = Environment.GetEnvironmentVariable("MUSESPACE_APPROVED_CH2_SELECTION");
        var pin = Environment.GetEnvironmentVariable("MUSESPACE_APPROVED_CH2_SHA256");
        if (path is not { Length: > 0 } || !Path.IsPathFullyQualified(path) || !IsDigest(pin))
            return null;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 1 or > MaxManifestBytes) return null;
            var raw = new byte[(int)file.Length];
            file.ReadExactly(raw);
            if (file.ReadByte() != -1 || !HashMatches(raw, pin!)) return null;
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (doc.RootElement.EnumerateObject().Any(x => !seen.Add(x.Name))) return null;
            var selected = doc.RootElement.Deserialize<Selection>(Named);
            if (selected is not { Schema: 1, Scope: "ApprovedChapter2SelectedCh1", SourceRevision: > 0, TargetRevision: > 0, ChainIndex: > 0, OutlineVersionUtcTicks: > 0 and <= 3155378975999999999L }
                || selected.ExpiresAtUtcTicks <= DateTime.UtcNow.Ticks || selected.ExpiresAtUtcTicks > DateTime.MaxValue.Ticks
                || !ValidText(selected.Goal) || !ValidText(selected.Summary) || !ValidText(selected.Point)
                || !IsDigest(selected.SourceTextSha256) || !IsDigest(selected.SourceApprovalSha256))
                return null;
            Guid[] ids = [selected.RunId, selected.OwnerId, selected.ProjectId, selected.BranchId, selected.OutlineId,
                selected.SourceChapterId, selected.SourceTaskId, selected.TargetChapterId, selected.TargetTaskId, selected.RequestId];
            if (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length) return null;
            return new(selected, pin!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    public bool MatchesAdmission(Guid? owner, Guid project, Guid chapter, Guid request)
        => IsCurrent() && owner == _selection.OwnerId && project == ProjectId && chapter == ChapterId && request == _selection.RequestId;

    public bool MatchesTask(BackgroundTaskRecord task, Guid run, string admittedPin)
        => IsCurrent() && run == RunId && string.Equals(admittedPin, Sha256, StringComparison.Ordinal)
            && task.Id == TaskId && task.UserId == _selection.OwnerId && task.StoryProjectId == ProjectId
            && task.ChapterId == ChapterId && task.ChapterVersion == ChapterVersion && task.RequestId == _selection.RequestId
            && task.TaskType == BackgroundTaskType.ApprovedSelectedChapterDraft;

    public async Task<VerifiedInput?> VerifySelectionAsync(ChapterDraftTracker tasks, MuseSpaceDbContext db, CancellationToken ct)
    {
        var ch1 = ApprovedBlankFirstChapter.ReadConfigured();
        if (!IsCurrent() || ch1 is null || ch1.Sha256 != _selection.SourceApprovalSha256
            || ch1.RunId != RunId || ch1.ProjectId != ProjectId || ch1.BranchId != _selection.BranchId
            || ch1.OutlineId != OutlineId || ch1.ChapterId != _selection.SourceChapterId || ch1.TaskId != _selection.SourceTaskId)
            return null;

        var outlineVersion = new DateTime(_selection.OutlineVersionUtcTicks, DateTimeKind.Utc);
        if (!await db.StoryProjects.AsNoTracking().AnyAsync(p => p.Id == ProjectId && p.UserId == _selection.OwnerId, ct)
            || !await db.OutlineChains.AsNoTracking().AnyAsync(b => b.Id == _selection.BranchId
                && b.StoryProjectId == ProjectId && b.Mode == GenerationMode.Original, ct)
            || !await db.StoryOutlines.AsNoTracking().AnyAsync(o => o.Id == OutlineId && o.StoryProjectId == ProjectId
                && o.ChainId == _selection.BranchId && o.ChainIndex == _selection.ChainIndex && o.UpdatedAt == outlineVersion && o.Mode == GenerationMode.Original && o.SourceNovelId == null
                && o.SourceRangeStart == null && o.SourceRangeEnd == null &&
                (o.BranchTopic == null || o.BranchTopic == "") && (o.ContinuationAnchor == null || o.ContinuationAnchor == ""), ct)
            || !await db.Chapters.AsNoTracking().AnyAsync(c => c.Id == ChapterId && c.StoryProjectId == ProjectId
                && c.StoryOutlineId == OutlineId && c.Number == 2 && c.Version == ChapterVersion && c.IdentityPolicyJson == null && !c.IdentityPolicyStale, ct))
            return null;

        var sourceTask = await tasks.FindAsync(ProjectId, _selection.SourceChapterId, _selection.SourceTaskId, ct);
        if (sourceTask is not { Status: BackgroundTaskStatus.Completed } || sourceTask.UserId != _selection.OwnerId
            || !ch1.MatchesTask(sourceTask, RunId, _selection.SourceApprovalSha256))
            return null;

        // Only read the selected submitted draft, never FinalText/current text, CandidateText or alternate rows.
        var source = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == _selection.SourceChapterId && c.StoryProjectId == ProjectId && c.StoryOutlineId == OutlineId
                && c.Number == 1 && c.Version == _selection.SourceRevision && c.LastDraftTaskId == _selection.SourceTaskId)
            .Select(c => c.DraftText).SingleOrDefaultAsync(ct);
        if (!ValidSelectedText(source)) return null;

        var receipt = await db.ChapterDraftTraces.AsNoTracking().Where(t => t.TaskId == sourceTask.Id)
            .Select(t => t.Payload).SingleOrDefaultAsync(ct);
        if (receipt is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(receipt);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var hashes = doc.RootElement.EnumerateObject().Where(p => p.NameEquals("savedTextHash")).ToArray();
            if (hashes.Length != 1 || hashes[0].Value.ValueKind != JsonValueKind.String ||
                !string.Equals(hashes[0].Value.GetString(), _selection.SourceTextSha256, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        catch (JsonException) { return null; }

        return new(source!, new(_selection.SourceChapterId, OutlineId, 1, null, false,
            _selection.SourceTextSha256.ToUpperInvariant()));
    }

    public async Task<VerifiedInput?> ReadFreshRunningAsync(ChapterDraftTracker tasks, MuseSpaceDbContext db, CancellationToken ct)
    {
        var fresh = ReadConfigured();
        if (fresh is null || fresh.Sha256 != Sha256 || fresh.RunId != RunId || fresh.TaskId != TaskId) return null;
        var task = await tasks.FindAsync(ProjectId, ChapterId, TaskId, ct);
        var now = DateTime.UtcNow;
        return task is { Status: BackgroundTaskStatus.Running, StartedAt: { } started } &&
            started <= now && started > now - ChapterDraftTracker.RunTimeout && fresh.MatchesTask(task, RunId, Sha256)
            ? await fresh.VerifySelectionAsync(tasks, db, ct) : null;
    }

    public Chapter TaskChapter() => new()
    {
        Id = ChapterId, StoryProjectId = ProjectId, StoryOutlineId = OutlineId, Number = 2, Version = ChapterVersion,
    };

    public ChapterContract WriterContract(VerifiedInput input)
    {
        var chapter = TaskChapter();
        chapter.Goal = _selection.Goal;
        chapter.Summary = _selection.Summary;
        chapter.MustIncludePoints = [_selection.Point];
        var outline = new StoryOutline { Id = OutlineId, StoryProjectId = ProjectId, Mode = GenerationMode.Original };
        return ContractBuilder.Build(ProjectId, chapter, outline, [chapter], options: null) with
        {
            ContinuationSource = input.Source,
            ContinuitySourcePolicy = ChapterContract.ApprovedCh2Predecessor,
        };
    }

    private bool ValidSelectedText(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSelectedTextBytes) return false;
        try
        {
            if (Utf8.GetByteCount(source) > MaxSelectedTextBytes) return false;
            return HashMatches(Utf8.GetBytes(source), _selection.SourceTextSha256);
        }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool ValidText(string? value) => value is { Length: > 0 and <= 4096 } && !string.IsNullOrWhiteSpace(value);
    private static bool IsDigest(string? hex)
        => hex is { Length: 64 } && hex.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    private static bool HashMatches(ReadOnlySpan<byte> data, string digest)
        => IsDigest(digest) && CryptographicOperations.FixedTimeEquals(SHA256.HashData(data), Convert.FromHexString(digest));
}
