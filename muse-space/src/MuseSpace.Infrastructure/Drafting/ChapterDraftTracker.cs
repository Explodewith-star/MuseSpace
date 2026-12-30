using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;

namespace MuseSpace.Infrastructure.Drafting;

public sealed class ChapterDraftTracker(MuseSpaceDbContext db)
{
    internal const string ProtectedPhysicalHoldCode = "PROTECTED_MODEL_RECEIPT_UNCONFIRMED";
    internal const string ProtectedPhysicalHoldStage = "模型回执待核";
    internal const string ProtectedPhysicalHoldMessage = "模型结果或回执未能确认。只核查原任务，不要重新提交或改用普通生成。";

    private static readonly JsonSerializerOptions TraceJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions ReceiptTraceJson = CreateReceiptTraceJson();
    private static readonly Dictionary<string, string> TracePropertyNames = ReceiptPropertyNames<ChapterDraftTraceResponse>();
    private static readonly Dictionary<string, string> WriterReceiptPropertyNames = ReceiptPropertyNames<ChapterWriterReceipt>();

    private static JsonSerializerOptions CreateReceiptTraceJson()
    {
        var options = new JsonSerializerOptions(TraceJson)
        {
            PropertyNameCaseInsensitive = false,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private static Dictionary<string, string> ReceiptPropertyNames<T>() =>
        ReceiptTraceJson.GetTypeInfo(typeof(T)).Properties
            .ToDictionary(p => p.Name, p => p.Name, StringComparer.OrdinalIgnoreCase);

    private static void RequireCanonicalNames(JsonElement value, Dictionary<string, string> names)
    {
        if (value.ValueKind != JsonValueKind.Object) return;
        foreach (var property in value.EnumerateObject())
        {
            if (names.TryGetValue(property.Name, out var canonical) && property.Name != canonical)
                throw new JsonException("Noncanonical property name in dispatch evidence.");
        }
    }

    public static readonly TimeSpan QueueTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RecoveryGrace = TimeSpan.FromMinutes(1);
    public const string ExpiredReceipt = "DRAFT_RECEIPT_EXPIRED";
    public const string UnconfirmedReceipt = "DRAFT_RECEIPT_UNCONFIRMED";
    public const string UnconfirmedReceiptMessage = "原任务结果或费用仍待核。只查询原请求，避免重复生成和计费。";

    public Task<Chapter?> ReadChapterAsync(Guid projectId, Guid chapterId, CancellationToken ct) =>
        db.Chapters.AsNoTracking().SingleOrDefaultAsync(c => c.StoryProjectId == projectId && c.Id == chapterId, ct);

    private IQueryable<BackgroundTaskRecord> ForChapter(Guid projectId, Guid chapterId) =>
        db.BackgroundTasks.AsNoTracking().Where(t => t.StoryProjectId == projectId && t.ChapterId == chapterId
            && (t.TaskType == BackgroundTaskType.ChapterDraftGeneration ||
                t.TaskType == BackgroundTaskType.ApprovedBlankChapterDraft ||
                t.TaskType == BackgroundTaskType.ApprovedSelectedChapterDraft ||
                t.TaskType == BackgroundTaskType.ApprovedBlankOriginalDraft));

    public Task<BackgroundTaskRecord?> FindAsync(Guid projectId, Guid chapterId, Guid? taskId, CancellationToken ct) =>
        ForChapter(projectId, chapterId).Where(t => taskId.HasValue ? t.Id == taskId :
                t.TaskType == BackgroundTaskType.ChapterDraftGeneration)
            .OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(ct);

    public Task<BackgroundTaskRecord?> FindRequestAsync(Guid projectId, Guid chapterId, Guid requestId, Guid? userId, CancellationToken ct) =>
        ForChapter(projectId, chapterId).SingleOrDefaultAsync(t => t.TaskType == BackgroundTaskType.ChapterDraftGeneration &&
            t.RequestId == requestId && t.UserId == userId, ct);

    public static string SubmissionFingerprint(GenerateChapterDraftRequest request) =>
        ChapterIdentityPolicy.SHA(JsonSerializer.Serialize(request, TraceJson));

    public async Task<bool> MatchesSubmissionAsync(Guid taskId, string fingerprint, CancellationToken ct)
    {
        var trace = await ReadReceiptTraceAsync(taskId, ct);
        return trace.Value?.SubmissionSha256 == fingerprint;
    }

    public async Task<bool> HasSubmissionFingerprintAsync(Guid taskId, CancellationToken ct) =>
        (await ReadReceiptTraceAsync(taskId, ct)).Value?.SubmissionSha256 is not null;

    private readonly record struct ReceiptTraceRead(ChapterDraftTraceResponse? Value, bool Unreadable = false);

    private async Task<ReceiptTraceRead> ReadReceiptTraceAsync(Guid taskId, CancellationToken ct)
    {
        try
        {
            var row = await db.ChapterDraftTraces.AsNoTracking().Where(t => t.TaskId == taskId)
                .Select(t => new { t.Payload }).SingleOrDefaultAsync(ct);
            if (row is null) return new(null);
            using var document = JsonDocument.Parse(row.Payload);
            var payload = document.RootElement;
            PersistedEvidenceJson.RequireUniqueProperties(payload);
            RequireCanonicalNames(payload, TracePropertyNames);
            if (payload.ValueKind == JsonValueKind.Object)
            {
                if (payload.TryGetProperty("writerReceipt"u8, out var writer))
                    RequireCanonicalNames(writer, WriterReceiptPropertyNames);
                if (payload.TryGetProperty("openingWriterReceipt"u8, out var opening))
                    RequireCanonicalNames(opening, WriterReceiptPropertyNames);
            }
            var trace = payload.Deserialize<ChapterDraftTraceResponse>(ReceiptTraceJson);
            return trace is null || string.IsNullOrWhiteSpace(trace.BuildVersion) ||
                trace.WriterInputTokens < 0 || trace.WriterOutputTokens < 0
                ? new(null, Unreadable: true)
                : new(trace);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or System.Data.Common.DbException)
        { return new(null, Unreadable: true); }
    }

    public async Task<ChapterDraftTaskResponse> DescribeReceiptAsync(BackgroundTaskRecord task, CancellationToken ct) =>
        await DescribeReceiptAsync(task, await ReadReceiptTraceAsync(task.Id, ct), ct);

    private async Task<ChapterDraftTaskResponse> DescribeReceiptAsync(BackgroundTaskRecord task,
        ReceiptTraceRead read, CancellationToken ct)
    {
        var response = ToResponse(task);
        var chapter = await ReadChapterAsync(task.StoryProjectId!.Value, task.ChapterId!.Value, ct);
        var trace = read.Value;
        var ordinary = task.TaskType == BackgroundTaskType.ChapterDraftGeneration && task.Provider != "DotCloud";
        if (read.Unreadable || ConflictingDispatchEvidence(task, trace))
            return response with { ReceiptState = "unconfirmed", CostState = "unknown",
                CanSubmitNewRequest = ordinary ? false : null };
        var received = ValidRawWriterReply(trace);
        var saved = chapter?.LastDraftTaskId == task.Id && !string.IsNullOrWhiteSpace(chapter.DraftText);
        var notSent = ProvedNotSent(task, trace);
        var receipt = saved ? "saved"
            : task.FailureCode is "VALIDATION_REJECTED" or "IDENTITY_POLICY_HOLD" or "ROLE_PROTOCOL_HOLD" or "MODEL_EMPTY" or "MODEL_FORMAT" ? "rejected"
            : received ? "received"
            : task.FailureCode is ExpiredReceipt or "MODEL_TIMEOUT" ? "expired"
            : notSent || task.Status == BackgroundTaskStatus.Pending ? "missing"
            : "unconfirmed";
        var cost = UsageRecorded(task, trace) ? "usageRecorded" : notSent ? "notStarted" : "unknown";
        // 定稿章允许重新生成草稿：新草稿与现定稿并存，采纳才替换（旧定稿归档）。
        bool? canSubmit = ordinary
            ? chapter is not null &&
              await FindAdmissionBlockerAsync(task.StoryProjectId.Value, task.ChapterId.Value, null, ct) is null
            : null;
        return response with { ReceiptState = receipt, CostState = cost, CanSubmitNewRequest = canSubmit };
    }

    private static bool ValidRawWriterReply(ChapterDraftTraceResponse? trace) =>
        trace is { WriterResponded: true, OriginalWriterReply: { } raw } &&
        trace.OriginalWriterReplySha256 == ChapterIdentityPolicy.SHA(raw);

    public async Task<(ChapterDraftTaskResponse Receipt, LocalDotPhases.NativeReceiptDisposition Disposition)>
        DescribeNativeReceiptAsync(BackgroundTaskRecord task, NativeFirstCaseApproval.Admission? admission, CancellationToken ct)
    {
        var read = await ReadReceiptTraceAsync(task.Id, ct);
        var receipt = await DescribeReceiptAsync(task, read, ct);
        if (admission is null || task.Id != admission.TaskId || task.RequestId != admission.RequestId ||
            task.Provider != LocalDotPhases.Provider || task.ChapterVersion != admission.ChapterVersion ||
            read.Unreadable || ConflictingDispatchEvidence(task, read.Value))
            return (receipt, LocalDotPhases.NativeReceiptDisposition.Unconfirmed);

        var trace = read.Value;
        if (trace is not ({ WriterResponded: true } or { OriginalWriterReply: not null } or { OriginalWriterReplySha256: not null }))
            return (receipt, LocalDotPhases.NativeReceiptDisposition.AwaitingWriter);
        if (receipt.ReceiptState != "received" || !ValidRawWriterReply(trace))
            return (receipt, LocalDotPhases.NativeReceiptDisposition.Unconfirmed);

        return (receipt, LocalDotPhases.ReadNativeWriterDisposition(admission, trace!.OriginalWriterReplySha256!,
            Encoding.UTF8.GetByteCount(trace.OriginalWriterReply!)));
    }

    private static bool UsageRecorded(BackgroundTaskRecord task, ChapterDraftTraceResponse? trace)
    {
        if (trace is null) return false;
        var proof = trace.WriterRequested ? trace.WriterReceipt : trace.OpeningWriterReceipt;
        if (proof is not null)
            return proof is { UsageRecorded: true, InputTokens: > 0, OutputTokens: >= 0 }
                && proof.TaskId == task.Id && proof.RequestId == task.RequestId;
        return trace is { WriterInputTokens: > 0, WriterOutputTokens: >= 0, WriterResponded: true, OriginalWriterReply: { } raw }
            && trace.OriginalWriterReplySha256 == ChapterIdentityPolicy.SHA(raw);
    }

    private static bool HasDispatchEvidence(ChapterDraftTraceResponse? trace) =>
        trace is { ModelDispatchStarted: true } or { WriterRequested: true } or { WriterResponded: true }
            or { WriterReceipt: not null } or { OpeningWriterReceipt: not null }
            or { OriginalWriterReply: not null } or { OriginalWriterReplySha256: not null }
            or { OriginalOpeningReply: not null } or { OriginalDraft: not null }
            or { WriterInputTokens: > 0 } or { WriterOutputTokens: > 0 };

    private static bool ConflictingDispatchEvidence(BackgroundTaskRecord task, ChapterDraftTraceResponse? trace) =>
        (trace?.ModelDispatchStarted == false ||
         task.StartedAt is null && task.FailureCode is ("QUEUE_TIMEOUT" or "ENQUEUE_INTERRUPTED")) &&
        HasDispatchEvidence(trace);

    private static bool ProvedNotSent(BackgroundTaskRecord task, ChapterDraftTraceResponse? trace) =>
        !HasDispatchEvidence(trace) &&
        (trace?.ModelDispatchStarted == false ||
         trace?.ModelDispatchStarted is null && task.StartedAt is null &&
         task.Status is BackgroundTaskStatus.Pending or BackgroundTaskStatus.Failed);

    public async Task<ChapterDraftRunPage> ListRunsAsync(Guid projectId, Guid chapterId, int offset, CancellationToken ct, BackgroundTaskStatus? status = null)
    {
        const int pageSize = 15;
        offset = Math.Max(0, offset);
        var query = ForChapter(projectId, chapterId);
        if (status is not null) query = query.Where(t => t.Status == status.Value);
        var runs = await query.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id)
            .Skip(offset).Take(pageSize + 1)
            .Select(t => new ChapterDraftRunSummary(t.Id, t.Status.ToString(), t.Stage, t.FailureCode, t.ErrorMessage,
                t.CreatedAt, t.Provider, t.Model, t.PostProcessingPending, t.PostProcessingWarning, t.TraceWarning))
            .ToListAsync(ct);
        return new(runs.Take(pageSize).ToList(), offset == 0 ? null : Math.Max(0, offset - pageSize),
            runs.Count > pageSize ? offset + pageSize : null, Jobs.ChapterDraftJob.BuildVersion);
    }

    public async Task<ChapterDraftTraceDetails?> ReadTraceAsync(Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct,
        Guid? verifiedOriginalDraftOwner = null)
    {
        var row = await (from task in ForChapter(projectId, chapterId).Where(t => t.Id == taskId &&
                             (t.TaskType != BackgroundTaskType.ApprovedBlankOriginalDraft ||
                              verifiedOriginalDraftOwner.HasValue && t.UserId == verifiedOriginalDraftOwner))
                         join trace in db.ChapterDraftTraces.AsNoTracking() on task.Id equals trace.TaskId into traces
                         from trace in traces.DefaultIfEmpty()
                         select new
                         {
                             Task = new ChapterDraftRunSummary(task.Id, task.Status.ToString(), task.Stage, task.FailureCode,
                                 task.ErrorMessage, task.CreatedAt, task.Provider, task.Model,
                                 task.PostProcessingPending, task.PostProcessingWarning, task.TraceWarning),
                             task.CandidateText,
                             Payload = trace == null ? null : trace.Payload
                         }).SingleOrDefaultAsync(ct);
        if (row is null) return null;
        if (row.Payload is null) return new(row.Task, null, row.CandidateText);
        try
        {
            var trace = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(row.Payload, TraceJson);
            if (trace is not null && trace.Reviews is not null && trace.Repairs is not null
                && trace.Steps is not null && trace.Materials is not null && trace.StructuralIssues is not null
                && trace.Reviews.All(r => r?.Scores is not null && r.MustInclude is not null))
            {
                trace.SubmissionSha256 = null;
                return new(row.Task, trace, row.CandidateText);
            }
        }
        catch (JsonException) { /* Keep task metadata and candidate independently readable. */ }
        return new(row.Task with { TraceWarning = "历史快照格式异常，无法还原该任务的完整评审。" }, null, row.CandidateText);
    }

    public async Task<List<AgentSuggestionResponse>> ReadChecksAsync(Guid projectId, Guid chapterId, CancellationToken ct)
    {
        var chapter = await ReadChapterAsync(projectId, chapterId, ct);
        if (chapter is null) return [];
        var hash = chapter.DraftText is { Length: > 0 } text ? ChapterStoryText.Fingerprint(text) : null;
        var rows = await db.AgentSuggestions.AsNoTracking()
            .Where(s => s.StoryProjectId == projectId && s.Category.EndsWith("Consistency")
                && ((s.SourceChapterId == chapterId && s.SourceDraftTaskId != null
                    && s.SourceDraftTaskId == chapter.LastDraftTaskId && s.SourceTextHash == hash)
                    || (s.SourceDraftTaskId == null && s.TargetEntityId == chapterId)))
            .OrderByDescending(s => s.CreatedAt).ToListAsync(ct);
        return rows.Select(s => new AgentSuggestionResponse
        {
            Id = s.Id, AgentRunId = s.AgentRunId, StoryProjectId = s.StoryProjectId,
            Category = s.Category, Title = s.Title, ContentJson = s.ContentJson, TargetEntityId = s.TargetEntityId,
            Status = s.Status.ToString(), CreatedAt = s.CreatedAt, SourceDraftTaskId = s.SourceDraftTaskId,
            SourceChapterId = s.SourceChapterId, SourceTextHash = s.SourceTextHash
        }).ToList();
    }

    public async Task SaveTraceAsync(Guid taskId, ChapterDraftTraceResponse trace, CancellationToken ct)
    {
        if (!await WriteTraceAsync(taskId, BackgroundTaskStatus.Running, trace, ct))
            throw new ChapterDraftTraceWriteException("生成任务已离开运行状态，无法保存诊断快照。");
    }

    private async Task<bool> WriteTraceAsync(Guid taskId, BackgroundTaskStatus expectedStatus,
        ChapterDraftTraceResponse trace, CancellationToken ct)
    {
        try
        {
            var main = trace.WriterReceipt;
            var opening = trace.OpeningWriterReceipt;
            var proof = main ?? opening;
            if (main is not null && (!trace.WriterRequested || main.Complete != trace.WriterResponded ||
                !ValidWriterReceipt(main, trace.OriginalWriterReply)) ||
                opening is not null && (trace.ModelDispatchStarted != true || !ValidWriterReceipt(opening, trace.OriginalOpeningReply)) ||
                opening is not null && main is not null && opening.RequestId != main.RequestId)
                throw new ChapterDraftTraceWriteException("Writer receipt binding is invalid.");
            bool ValidWriterReceipt(ChapterWriterReceipt receipt, string? original) =>
                receipt.TaskId == taskId && receipt.Complete == (original is not null) &&
                (!receipt.UsageRecorded || (receipt.InputTokens > 0 && receipt.OutputTokens >= 0)) &&
                (!receipt.Complete || (receipt.UsageRecorded && !string.IsNullOrWhiteSpace(receipt.ResponseId)));
            if (!ChapterSummaryEvidence.ReceiptBound(trace)||
                (trace.RoleSemanticReply is null)!=(trace.RoleSemanticReplySha256 is null)||
                trace.RoleSemanticReply is { } semantic&&ChapterIdentityPolicy.SHA(semantic)!=trace.RoleSemanticReplySha256||
                (trace.OriginalDraft is null) != (trace.OriginalDraftSha256 is null) ||
                trace.OriginalDraft is { } draft && MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(draft)!=trace.OriginalDraftSha256 ||
                (trace.OriginalWriterReply is null)!=(trace.OriginalWriterReplySha256 is null) ||
                trace.OriginalWriterReply is { } raw && MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(raw)!=trace.OriginalWriterReplySha256||
                (trace.OriginalStructuredBody is null)!=(trace.OriginalStructuredBodySha256 is null)||
                trace.OriginalStructuredBody is { } structure&&(ChapterIdentityPolicy.SHA(structure)!=trace.OriginalStructuredBodySha256||
                    trace.OriginalWriterReply is null||ChapterRoleTokenProtocol.ExactStructuredBody(trace.OriginalWriterReply)!=structure)||
                (trace.OriginalRenderedSummary is null)!=(trace.OriginalRenderedSummarySha256 is null)||
                trace.OriginalRenderedSummary is { } summary&&ChapterIdentityPolicy.SHA(summary)!=trace.OriginalRenderedSummarySha256||
                (trace.OriginalWriterProtocol is null&&(trace.OriginalStructuredBody is not null||trace.OriginalRenderedDraftSha256 is not null||trace.OriginalRenderedSummary is not null))||
                (trace.OriginalWriterProtocol is not null&&(trace.OriginalWriterProtocol!=ChapterRoleTokenProtocol.Version||
                    trace.OriginalStructuredBody is not null&&trace.OriginalWriterReply is null||
                    (trace.OriginalDraft is null)!=(trace.OriginalRenderedDraftSha256 is null)||
                    (trace.OriginalDraft is null)!=(trace.OriginalRenderedSummary is null)||
                    trace.OriginalDraft is not null&&(trace.OriginalStructuredBody is null||trace.OriginalDraftSha256!=trace.OriginalRenderedDraftSha256))))
                throw new ChapterDraftTraceWriteException("writer first output hash mismatch");
            var payload = JsonSerializer.Serialize(trace, TraceJson);
            var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO chapter_draft_traces ("TaskId", "Payload")
                SELECT "Id", {payload} FROM background_tasks
                WHERE "Id" = {taskId} AND "Status" = {(int)expectedStatus}
                  AND (NOT {proof is not null} OR ("RequestId" IS NOT DISTINCT FROM CAST({proof?.RequestId} AS uuid)
                    AND CAST({proof?.ObservedAt} AS timestamptz) >= "StartedAt"
                    AND CAST({proof?.ObservedAt} AS timestamptz) < "StartedAt" + {RunTimeout}
                    AND CAST({proof?.ObservedAt} AS timestamptz) <= clock_timestamp()))
                  AND (CAST({trace.OriginalWriterReplySha256} AS text) IS NULL
                    OR "StartedAt" > clock_timestamp() - {RunTimeout}
                    OR EXISTS (SELECT 1 FROM chapter_draft_traces old WHERE old."TaskId" = {taskId}
                        AND old."Payload"::jsonb ->> 'originalWriterReplySha256' = {trace.OriginalWriterReplySha256}))
                FOR UPDATE
                ON CONFLICT ("TaskId") DO UPDATE SET "Payload" = CASE
                    WHEN chapter_draft_traces."Payload"::jsonb ->> 'submissionSha256' IS NOT NULL
                    THEN jsonb_set(EXCLUDED."Payload"::jsonb, ARRAY['submissionSha256'],
                         chapter_draft_traces."Payload"::jsonb -> 'submissionSha256')::text
                    ELSE EXCLUDED."Payload" END
                WHERE NULLIF(chapter_draft_traces."Payload"::jsonb -> 'recoveryAttempt', 'null'::jsonb)
                      IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'recoveryAttempt', 'null'::jsonb)
                  AND (chapter_draft_traces."Payload"::jsonb ->> 'modelDispatchStarted' IS DISTINCT FROM 'true'
                       OR EXCLUDED."Payload"::jsonb ->> 'modelDispatchStarted' = 'true')
                  AND (chapter_draft_traces."Payload"::jsonb -> 'writerReceipt' IS NULL
                       OR chapter_draft_traces."Payload"::jsonb -> 'writerReceipt' = EXCLUDED."Payload"::jsonb -> 'writerReceipt')
                  AND (chapter_draft_traces."Payload"::jsonb -> 'openingWriterReceipt' IS NULL
                       OR (chapter_draft_traces."Payload"::jsonb -> 'openingWriterReceipt' = EXCLUDED."Payload"::jsonb -> 'openingWriterReceipt'
                           AND chapter_draft_traces."Payload"::jsonb -> 'originalOpeningReply'
                               IS NOT DISTINCT FROM EXCLUDED."Payload"::jsonb -> 'originalOpeningReply'))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalDraft', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalDraft', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalDraft', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalDraftSha256', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalDraftSha256', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalDraftSha256', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterReply', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterReply', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalWriterReply', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterReplySha256', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterReplySha256', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalWriterReplySha256', 'null'::jsonb))
                  AND ((NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterReply', 'null'::jsonb) IS NULL
                       AND NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalDraft', 'null'::jsonb) IS NULL)
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterProtocol', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalWriterProtocol', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterProtocol', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalWriterProtocol', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalWriterProtocol', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalStructuredBody', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalStructuredBody', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalStructuredBody', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalStructuredBodySha256', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalStructuredBodySha256', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalStructuredBodySha256', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalRenderedDraftSha256', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalRenderedDraftSha256', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalRenderedDraftSha256', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalRenderedSummary', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalRenderedSummary', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalRenderedSummary', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalRenderedSummarySha256', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'originalRenderedSummarySha256', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'originalRenderedSummarySha256', 'null'::jsonb))
                  AND ((NULLIF(chapter_draft_traces."Payload"::jsonb -> 'requiredSummaryEvidenceProtocol', 'null'::jsonb) IS NULL
                       AND COALESCE(chapter_draft_traces."Payload"::jsonb ->> 'writerRequested', 'false') = 'false')
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'requiredSummaryEvidenceProtocol', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'requiredSummaryEvidenceProtocol', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'summaryEvidence', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'summaryEvidence', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'summaryEvidence', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'roleSemanticReply', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'roleSemanticReply', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'roleSemanticReply', 'null'::jsonb))
                  AND (NULLIF(chapter_draft_traces."Payload"::jsonb -> 'roleSemanticReplySha256', 'null'::jsonb) IS NULL
                    OR NULLIF(chapter_draft_traces."Payload"::jsonb -> 'roleSemanticReplySha256', 'null'::jsonb)
                       IS NOT DISTINCT FROM NULLIF(EXCLUDED."Payload"::jsonb -> 'roleSemanticReplySha256', 'null'::jsonb))
                """, ct);
            return rows == 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new ChapterDraftTraceWriteException("未能保存生成诊断快照。", ex);
        }
    }

    private IQueryable<BackgroundTaskRecord> SubmissionConflicts(Guid projectId, Guid chapterId, Guid? requestId)
        => ForChapter(projectId, chapterId).Where(t => (requestId != null && t.RequestId == requestId)
            || t.Status == BackgroundTaskStatus.Running || t.Status == BackgroundTaskStatus.Pending
            // An unresolved protected send must not become an ordinary submission, even with a new request ID.
            || ((t.TaskType == BackgroundTaskType.ApprovedBlankChapterDraft ||
                 t.TaskType == BackgroundTaskType.ApprovedBlankOriginalDraft) && t.Status == BackgroundTaskStatus.Failed
                && t.FailureCode == ProtectedPhysicalHoldCode));

    public Task<bool> HasProtectedSubmissionConflictAsync(Guid projectId, Guid chapterId, Guid? requestId, CancellationToken ct)
        => SubmissionConflicts(projectId, chapterId, requestId)
            .AnyAsync(t => t.TaskType != BackgroundTaskType.ChapterDraftGeneration, ct);

    private async Task<BackgroundTaskRecord?> FindAdmissionBlockerAsync(Guid projectId, Guid chapterId, Guid? requestId, CancellationToken ct)
    {
        var live = await SubmissionConflicts(projectId, chapterId, requestId)
            .OrderByDescending(t => t.TaskType != BackgroundTaskType.ChapterDraftGeneration)
            .ThenByDescending(t => requestId != null && t.RequestId == requestId)
            .FirstOrDefaultAsync(ct);
        if (live is not null) return live;

        var past = await ForChapter(projectId, chapterId)
            .Where(t => t.TaskType == BackgroundTaskType.ChapterDraftGeneration && !t.AbandonedByAuthor
                && (t.Status == BackgroundTaskStatus.Failed || t.Status == BackgroundTaskStatus.Completed && t.StartedAt != null))
            .OrderByDescending(t => t.CreatedAt).ToListAsync(ct);
        foreach (var task in past)
        {
            var read = await ReadReceiptTraceAsync(task.Id, ct);
            if (read.Unreadable || ConflictingDispatchEvidence(task, read.Value) ||
                (task.Status == BackgroundTaskStatus.Failed ? !ProvedNotSent(task, read.Value) : !UsageRecorded(task, read.Value)))
                return task;
        }
        return null;
    }

    public async Task<(BackgroundTaskRecord Task, bool Created)> CreateAsync(
        Chapter chapter, Guid? userId, Guid? requestId, CancellationToken ct, Guid? approvedTaskId = null,
        BackgroundTaskType approvalLane = BackgroundTaskType.ApprovedBlankChapterDraft,
        string? initialProvider = null, string? submissionSha256 = null)
    {
        var ordinary = approvedTaskId is null && initialProvider is null;
        await using var admission = ordinary ? await db.Database.BeginTransactionAsync(ct) : null;
        if (admission is not null)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT \"Id\" FROM chapters WHERE \"Id\" = {chapter.Id} FOR UPDATE", ct);
        var existing = await FindAdmissionBlockerAsync(chapter.StoryProjectId, chapter.Id, requestId, ct);
        if (existing is not null) return (existing, false);

        if (initialProvider == "DotCloud" &&
            await FindLocalOriginalAsync(chapter.StoryProjectId, chapter.Id, ct) is { } original)
            return (original, false);

        var record = new BackgroundTaskRecord
        {
            Id = initialProvider == "DotCloud" ? chapter.Id : approvedTaskId ?? Guid.NewGuid(),
            StoryProjectId = chapter.StoryProjectId,
            ChapterId = chapter.Id,
            ChapterVersion = chapter.Version,
            UserId = userId,
            RequestId = requestId,
            Provider = initialProvider,
            TaskType = approvedTaskId.HasValue ? approvalLane
                : BackgroundTaskType.ChapterDraftGeneration,
            Status = BackgroundTaskStatus.Pending,
            Title = $"第 {chapter.Number} 章 草稿生成",
            Stage = "排队中",
        };
        db.BackgroundTasks.Add(record);
        var receipt = submissionSha256 is null ? null : new ChapterDraftTrace
        {
            TaskId = record.Id,
            Payload = JsonSerializer.Serialize(new ChapterDraftTraceResponse
            {
                BuildVersion = Jobs.ChapterDraftJob.BuildVersion,
                ChapterVersion = chapter.Version,
                SubmissionSha256 = submissionSha256
            }, TraceJson)
        };
        if (receipt is not null) db.ChapterDraftTraces.Add(receipt);
        try
        {
            await db.SaveChangesAsync(ct);
            if (admission is not null) await admission.CommitAsync(ct);
            db.Entry(record).State = EntityState.Detached;
            if (receipt is not null) db.Entry(receipt).State = EntityState.Detached;
            return (record, true);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(record).State = EntityState.Detached;
            if (receipt is not null) db.Entry(receipt).State = EntityState.Detached;
            var concurrent = await FindAdmissionBlockerAsync(chapter.StoryProjectId, chapter.Id, requestId, ct);
            if (concurrent is null && initialProvider == "DotCloud")
                concurrent = await FindLocalOriginalAsync(chapter.StoryProjectId, chapter.Id, ct);
            if (concurrent is null) throw;
            return (concurrent, false);
        }
    }

    public Task<BackgroundTaskRecord?> FindLocalOriginalAsync(Guid project, Guid chapter, CancellationToken ct)
        => db.BackgroundTasks.AsNoTracking().Where(t => t.StoryProjectId == project && t.ChapterId == chapter
            && t.Provider == "DotCloud").OrderBy(t => t.CreatedAt).FirstOrDefaultAsync(ct);

    /// <summary>作者放弃一个已失败的普通生成任务：记录与追踪保留，不再拦截新生成。
    /// 受保护通道任务不可放弃（防绕过回执核对）。返回是否成功标记。</summary>
    public async Task<bool> AbandonFailedTaskAsync(Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct)
    {
        var task = await db.BackgroundTasks.SingleOrDefaultAsync(t => t.Id == taskId
            && t.StoryProjectId == projectId && t.ChapterId == chapterId
            && t.TaskType == BackgroundTaskType.ChapterDraftGeneration
            && t.Provider != "DotCloud"
            && t.Status == BackgroundTaskStatus.Failed && !t.AbandonedByAuthor, ct);
        if (task is null) return false;
        task.AbandonedByAuthor = true;
        task.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        db.Entry(task).State = EntityState.Detached;
        return true;
    }

    public Task SetJobIdAsync(Guid taskId, string jobId, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.HangfireJobId, jobId), ct);

    public async Task<bool> StartAsync(Guid taskId, CancellationToken ct,
        BackgroundTaskType lane = BackgroundTaskType.ChapterDraftGeneration)
    {
        var now = DateTime.UtcNow;
        var queuedAfter = now - QueueTimeout;
        var updated = await db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Pending &&
            t.TaskType == lane && t.CreatedAt > queuedAfter && t.CreatedAt <= now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, BackgroundTaskStatus.Running)
                .SetProperty(t => t.Progress, 5)
                .SetProperty(t => t.Stage, "准备生成")
                .SetProperty(t => t.StartedAt, now)
                .SetProperty(t => t.UpdatedAt, now), ct);
        return updated == 1;
    }

    public Task SetStageAsync(Guid taskId, string stage, int progress, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Stage, stage).SetProperty(t => t.Progress, progress)
                .SetProperty(t => t.UpdatedAt, DateTime.UtcNow), ct);

    public Task SetModelAsync(Guid taskId, string provider, string? model, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Provider, provider).SetProperty(t => t.Model, model), ct);

    public Task FinishPostProcessingAsync(Guid taskId, string? warning, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Completed && t.PostProcessingPending)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PostProcessingWarning, warning)
                .SetProperty(t => t.PostProcessingPending, false).SetProperty(t => t.UpdatedAt, DateTime.UtcNow), ct);

    public async Task FinishAsync(
        BackgroundTaskRecord task, BackgroundTaskStatus expectedStatus, string? failureCode,
        string? message, CancellationToken ct, string? candidate = null,
        IReadOnlyList<ChapterDraftValidationDetail>? validation = null, bool postProcessingPending = false,
        ChapterDraftTraceResponse? trace = null, string? traceWarning = null)
    {
        if (string.IsNullOrWhiteSpace(candidate)) candidate = null;
        var details = validation is { Count: > 0 } ? JsonSerializer.Serialize(validation) : null;
        var finished = DateTime.UtcNow;
        var status = failureCode == null ? BackgroundTaskStatus.Completed : BackgroundTaskStatus.Failed;
        var progress = status == BackgroundTaskStatus.Completed ? 100 : 0;
        // Keep the persisted task enum compatible; the failure code and stage distinguish a
        // read-only HOLD from a retryable failure, and Running recovery will not pick it up.
        var soloOriginal = task.TaskType == BackgroundTaskType.ApprovedBlankOriginalDraft;
        var physicalHold = (task.TaskType == BackgroundTaskType.ApprovedBlankChapterDraft || soloOriginal)
            && expectedStatus == BackgroundTaskStatus.Running && failureCode == ProtectedPhysicalHoldCode;
        var originalRecorded = soloOriginal && status == BackgroundTaskStatus.Completed;

        await using var transaction = candidate is null && trace is null ? null : await db.Database.BeginTransactionAsync(ct);
        if (trace is not null && !await WriteTraceAsync(task.Id, expectedStatus, trace, ct))
            return;

        var updated = await db.BackgroundTasks.Where(t => t.Id == task.Id && t.Status == expectedStatus)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, status)
                .SetProperty(t => t.Progress, progress)
                .SetProperty(t => t.Stage, t => physicalHold ? ProtectedPhysicalHoldStage
                    : originalRecorded ? "初稿已保存（未评审）" : t.Stage)
                .SetProperty(t => t.StatusMessage, physicalHold ? ProtectedPhysicalHoldStage
                    : originalRecorded ? "初稿已保存（未评审）" : status == BackgroundTaskStatus.Completed ? "草稿已保存" : "草稿生成失败")
                .SetProperty(t => t.FinishedAt, finished)
                .SetProperty(t => t.UpdatedAt, finished)
                .SetProperty(t => t.FailureCode, failureCode)
                .SetProperty(t => t.ErrorMessage, message)
                .SetProperty(t => t.PostProcessingPending, postProcessingPending)
                .SetProperty(t => t.TraceWarning, traceWarning)
                .SetProperty(t => t.CandidateText, candidate)
                .SetProperty(t => t.ValidationDetails, details), ct);

        if (updated == 1)
        {
            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }
    }

    public Task<bool> WasApprovedDraftSavedAsync(Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct)
        => db.Chapters.AsNoTracking().AnyAsync(c => c.StoryProjectId == projectId &&
            c.Id == chapterId && c.LastDraftTaskId == taskId, ct);

    public Task<List<BackgroundTaskRecord>> FindExpiredAsync(CancellationToken ct)
    {
        var pendingBefore = DateTime.UtcNow - QueueTimeout;
        var runningBefore = DateTime.UtcNow - RunTimeout - RecoveryGrace;
        return db.BackgroundTasks.AsNoTracking()
            .Where(t => t.ChapterId != null &&
                (t.TaskType == BackgroundTaskType.ChapterDraftGeneration || t.TaskType == BackgroundTaskType.ApprovedBlankChapterDraft ||
                    t.TaskType == BackgroundTaskType.ApprovedSelectedChapterDraft)
                && ((t.Status == BackgroundTaskStatus.Pending && t.CreatedAt < pendingBefore)
                    || (t.Status == BackgroundTaskStatus.Running && t.StartedAt < runningBefore)))
            .OrderBy(t => t.CreatedAt).Take(100).ToListAsync(ct);
    }

    public Task<List<BackgroundTaskRecord>> FindExpiredPostProcessingAsync(CancellationToken ct)
    {
        var before = DateTime.UtcNow - RunTimeout - QueueTimeout;
        return db.BackgroundTasks.AsNoTracking()
            .Where(t => t.ChapterId != null && t.TaskType == BackgroundTaskType.ChapterDraftGeneration
                && t.PostProcessingPending && t.FinishedAt < before)
            .OrderBy(t => t.FinishedAt).Take(100).ToListAsync(ct);
    }

    public static ChapterDraftTaskResponse ToResponse(BackgroundTaskRecord task) => new(
        task.Id, task.RequestId, task.ChapterId!.Value, task.Status.ToString(), task.Stage, task.ErrorMessage, task.FailureCode,
        task.PostProcessingWarning, task.PostProcessingPending, task.CreatedAt, task.StartedAt, task.FinishedAt,
        task.FinishedAt is { } finished ? (long)(finished - task.CreatedAt).TotalMilliseconds : null,
        task.Provider, task.Model, task.CandidateText is null ? null : task.Id, task.CandidateText,
        task.CandidateText?.Length ?? 0,
        task.ValidationDetails is { } details
            ? JsonSerializer.Deserialize<ChapterDraftValidationDetail[]>(details) ?? []
            : [], task.TraceWarning);
}

internal sealed class ChapterDraftTraceWriteException(string message, Exception? inner = null) : Exception(message, inner);
