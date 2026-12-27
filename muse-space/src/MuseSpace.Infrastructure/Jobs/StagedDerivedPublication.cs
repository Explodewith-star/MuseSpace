using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>Same-task, append-only candidate sets. Never commits live memory during inference.</summary>
public static class StagedDerivedPublication
{
    public const string Provider = "DotCloud";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Steps = ["events", "facts", "threads"];
    private static string Digest(JsonElement data) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, Json)));

    public static async Task<bool> RequiresStagingAsync(MuseSpaceDbContext db, DraftOrigin? origin)
        => origin is not null && await db.BackgroundTasks.AsNoTracking().AnyAsync(t =>
            t.Id == origin.TaskId && t.Provider == Provider);

    public static async Task<bool> StageAsync<T>(MuseSpaceDbContext db, DraftOrigin origin, string step,
        IReadOnlyList<T> rows)
    {
        if (!Steps.Contains(step) || rows.Count > 80) return false;
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM chapters WHERE "Id" = {origin.ChapterId}
             AND "StoryProjectId" = {origin.ProjectId} FOR UPDATE
            """);
        var chapter = await db.Chapters.AsNoTracking().SingleOrDefaultAsync(c =>
            c.Id == origin.ChapterId && c.StoryProjectId == origin.ProjectId);
        if (!origin.Matches(chapter, true) || !string.IsNullOrEmpty(chapter!.FinalText)) return false;
        var task = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t =>
            t.Id == origin.TaskId && t.StoryProjectId == origin.ProjectId && t.ChapterId == origin.ChapterId
            && t.Provider == Provider && t.TaskType == BackgroundTaskType.ChapterDraftGeneration
            && t.Status == BackgroundTaskStatus.Completed && t.PostProcessingPending);
        if (task?.UserId is not Guid owner ||
            !await db.StoryProjects.AsNoTracking().AnyAsync(p => p.Id == origin.ProjectId && p.UserId == owner))
            return false;

        var stored = await ReadTraceAsync(db, task.Id, CancellationToken.None);
        if (stored is null) return false;
        var trace = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(stored, Json);
        if (trace?.Contract is null || !origin.MatchesContract(trace.Contract) || trace.SavedTextHash != origin.Hash ||
            trace.DerivedPublication is not null || trace.PostProcessing.Count != 0)
            return false;
        var payload = JsonSerializer.SerializeToElement(rows, Json);
        if (payload.GetRawText().Length > 256_000) return false;
        if (trace.StagedDerived.Any(x => x.Step == step)) return false; // no replacing a prior receipt
        if (GenerationVersion(task.ChapterVersion) is not uint generationVersion
            || !ReadContractPins(trace, chapter.ContractSnapshot, origin, out var pinned)) return false;
        var stage = new StagedDerivedOutput(step, owner, origin.ProjectId, origin.OutlineId, origin.ChapterId,
            origin.Number, origin.TaskId, chapter.Version, origin.Hash, Digest(payload), payload);
        trace.StagedDerived.Add(stage);

        var updated = JsonSerializer.Serialize(trace, Json);
        var changed = await db.ChapterDraftTraces.Where(t => t.TaskId == task.Id && t.Payload == stored)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Payload, updated));
        if (changed != 1) return false;
        await tx.CommitAsync();
        // If sealing fails after DB commit the candidate remains unpublished. Do not infer the missing proof,
        // re-run inference or re-seal from the mutable trace.
        DotLocalProofLedger.SealStage(stage, generationVersion, pinned);
        return true;
    }

    public static async Task<bool> IsManagedChapterAsync(MuseSpaceDbContext db, Guid project, Guid chapter,
        CancellationToken ct = default)
        => await db.BackgroundTasks.AsNoTracking().AnyAsync(t => t.StoryProjectId == project && t.ChapterId == chapter
            && t.TaskType == BackgroundTaskType.ChapterDraftGeneration && t.Provider == Provider, ct);

    public static async Task<bool> UsesManagedDraftEvidenceAsync(MuseSpaceDbContext db, ChapterResponse chapter,
        CancellationToken ct)
    {
        if (chapter.LastDraftTaskId is null && chapter.DraftText is null && chapter.DraftSummary is null &&
            chapter.FinalText is null)
            return false;

        var origin = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == chapter.Id && c.StoryProjectId == chapter.StoryProjectId)
            .Select(c => new
            {
                c.Version,
                c.ContractSnapshot,
                Provider = db.BackgroundTasks.Where(t => t.Id == c.LastDraftTaskId)
                    .Select(t => t.Provider).FirstOrDefault(),
                HasChapterTask = db.BackgroundTasks.Any(t => t.Id == c.LastDraftTaskId &&
                    t.StoryProjectId == c.StoryProjectId && t.ChapterId == c.Id &&
                    t.TaskType == BackgroundTaskType.ChapterDraftGeneration)
            }).SingleOrDefaultAsync(ct);

        if (origin is null || origin.Version != chapter.AdoptionVersion)
            return chapter.ManagedPublication || chapter.FirstCaseNativeDraft;
        if (origin.Provider == Provider)
            return true;
        // An ordinary manual save clears both the task and contract. A native contract outlives a bad task pointer.
        if (origin.ContractSnapshot is null)
            return chapter.ManagedPublication && !origin.HasChapterTask && chapter.DraftSummary is not null;

        try
        {
            using var contract = JsonDocument.Parse(origin.ContractSnapshot);
            if (contract.RootElement.ValueKind == JsonValueKind.Object &&
                contract.RootElement.TryGetProperty("continuitySourcePolicy", out var policy) &&
                policy.ValueKind == JsonValueKind.String && policy.GetString() == NativeFirstCaseApproval.Policy)
                return true;
        }
        catch (JsonException)
        {
            return chapter.ManagedPublication || chapter.FirstCaseNativeDraft;
        }

        return chapter.ManagedPublication && !origin.HasChapterTask;
    }

    public static async Task<string> ReadStateAsync(MuseSpaceDbContext db, Guid owner, ChapterResponse chapter, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(chapter.FinalText))
            return await IsSelectedAsync(db, owner, chapter.StoryProjectId, chapter.StoryOutlineId, chapter.Id, ct,
                expectedVersion: chapter.AdoptionVersion)
                ? "published" : "held";
        if (chapter.LastDraftTaskId is not Guid taskId || chapter.DraftTextHash is not string hash) return "pending";
        var current = await (from t in db.BackgroundTasks.AsNoTracking()
            join q in db.ChapterDraftTraces.AsNoTracking() on t.Id equals q.TaskId
            where t.Id == taskId && t.UserId == owner && t.StoryProjectId == chapter.StoryProjectId
                && t.ChapterId == chapter.Id && t.Provider == Provider && t.TaskType == BackgroundTaskType.ChapterDraftGeneration
                && t.Status == BackgroundTaskStatus.Completed && t.FailureCode == null
                && t.PostProcessingWarning == null && t.TraceWarning == null
            select new { t.PostProcessingPending, t.ChapterVersion, t.RequestId, q.Payload }).SingleOrDefaultAsync(ct);
        if (current is null) return "held";
        if (current.PostProcessingPending) return "pending";
        try
        {
            var origin = new DraftOrigin(chapter.StoryProjectId, chapter.Id, taskId, chapter.StoryOutlineId,
                chapter.Number, hash);
            var stored = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(current.Payload, Json);
            var snapshot = await db.Chapters.AsNoTracking().Where(c => c.Id == chapter.Id
                && c.StoryProjectId == chapter.StoryProjectId && c.Version == chapter.AdoptionVersion)
                .Select(c => c.ContractSnapshot).SingleOrDefaultAsync(ct);
            var roleLane=(chapter.IdentityPolicy?.Version==2&&LocalIdentityPolicyPin.RoleLifecycleRequested)||stored?.SummaryEvidence is not null||stored?.RoleSemanticReply is not null;
            if (GenerationVersion(current.ChapterVersion) is not uint gen ||
                (roleLane && (chapter.IdentityPolicy?.Version != 2 ||
                    !ValidRoleTrace(stored, snapshot, ChapterIdentityPolicy.Serialize(chapter.IdentityPolicy),
                        chapter.DraftText, chapter.DraftSummary, owner, origin.ProjectId, origin.OutlineId, origin.Number))))
                return "held";
            if (stored?.SyntheticRetrySavedVersion is uint savedVersion)
            {
                using var document = JsonDocument.Parse(current.Payload);
                PersistedEvidenceJson.RequireUniqueProperties(document.RootElement);
                return savedVersion == chapter.AdoptionVersion && snapshot is not null &&
                    stored.Contract is not null && origin.MatchesContract(stored.Contract) &&
                    stored.SavedTextHash == origin.Hash && stored.OriginalDraft == chapter.DraftText &&
                    stored.SavedSummary == chapter.DraftSummary && stored.OriginalWriterReply is { Length: > 0 } raw &&
                    stored.OriginalWriterReplySha256 == ChapterIdentityPolicy.SHA(raw) &&
                    current.RequestId is Guid request && NativeFirstCaseApproval.VerifyCompletedSyntheticRetry(
                        db.Database.GetConnectionString(), origin, owner, request, gen, stored.OriginalWriterReplySha256) &&
                    ReadContractPins(stored, snapshot, origin, out var syntheticPins) &&
                    await NativeFirstCaseApproval.VerifyRetainedContinuationSelectionsAsync(db, origin.ChapterId,
                        owner, origin.ProjectId, origin.OutlineId, origin.Number, syntheticPins, false, ct) &&
                    DotLocalProofLedger.VerifyEvidence(stored.SelectedSourceEvidence, owner, origin.ProjectId,
                        origin.OutlineId, origin.ChapterId, origin.Number, gen, taskId, origin.Hash, syntheticPins) &&
                    await VerifyPreviouslySelectedAsync(db, owner, origin.ProjectId, origin.OutlineId, origin.Number, syntheticPins, ct) &&
                    await SelectedEvidenceStillCurrentAsync(db, stored.SelectedSourceEvidence, origin.ProjectId,
                        origin.OutlineId, origin.Number, chapter.DraftText, syntheticPins, ct)
                    ? "savedUnpublished" : "held";
            }

            return NativeFirstCaseApproval.VerifyCompletedBudget(taskId,owner,origin.ProjectId,origin.OutlineId,origin.ChapterId,origin.Number,gen) &&
                IsComplete(stored, origin, owner, chapter.AdoptionVersion) &&
                ReadContractPins(stored, snapshot, origin, out var pinned) &&
                await NativeFirstCaseApproval.VerifyRetainedContinuationSelectionsAsync(db,taskId,owner,origin.ProjectId,origin.OutlineId,origin.Number,pinned,true,ct) &&
                DotLocalProofLedger.VerifyStages(stored!, owner, origin.ProjectId, origin.OutlineId, origin.ChapterId,
                    origin.Number, gen, taskId, current.RequestId, pinned, roleLane) &&
                await VerifyPreviouslySelectedAsync(db, owner, origin.ProjectId, origin.OutlineId, origin.Number, pinned, ct) &&
                await SelectedEvidenceStillCurrentAsync(db, stored!.SelectedSourceEvidence, origin.ProjectId,
                    origin.OutlineId, origin.Number, chapter.DraftText, pinned, ct)
                ? "ready" : "held";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or LocalDotHoldException)
        { return "held"; }
    }

    private static bool ValidRoleTrace(ChapterDraftTraceResponse? trace,string? snapshot,string? identityJson,
        string? body,string? summary, Guid owner,Guid project,Guid outline,int number)
    {
        var native=NativeFirstCaseApproval.PreparedIds(project).Outline==outline;
        if(!native&&!LocalIdentityPolicyPin.RoleLifecycleMatches(owner,project,outline)||trace is null||
            ChapterIdentityPolicy.Read(identityJson) is not {Version:2} policy||
            string.IsNullOrWhiteSpace(snapshot)||body is not {Length:>0}||summary is not {Length:>0}||
            trace.OriginalDraft!=body||trace.OriginalRenderedSummary!=summary||
            trace.RoleSemanticReply is not {Length:>0} semantic||trace.RoleSemanticReplySha256!=ChapterIdentityPolicy.SHA(semantic)||
            !ChapterSummaryEvidence.ValidateTrace(trace,policy)||trace.Reviews.Count!=1||
            trace.Reviews[0] is not {Status:"Passed",Attempt:1} review||
            review.TextHash!=ChapterStoryText.Fingerprint(body)) return false;
        var contract=JsonSerializer.Deserialize<ChapterContract>(snapshot,Json);
        if(contract?.IdentityPolicy is not {Version:2} cp||ChapterIdentityPolicy.Serialize(cp)!=identityJson||
            contract.ProjectId!=project||contract.OutlineId!=outline||contract.ChapterNumber!=number||
            contract.GenerationMode!=GenerationMode.Original||
            (native ? contract.ContinuitySourcePolicy!=NativeFirstCaseApproval.Policy||
                     !NativeFirstCaseApproval.IsRoleAdmission(owner,project,outline,contract.ChapterId,number) :
                     contract.ContinuitySourcePolicy is not null)||
            trace.Contract is not {ValueKind:JsonValueKind.Object} stored||
            !stored.TryGetProperty("identityPolicy",out var sp)||
            sp.Deserialize<ChapterIdentityPolicy>(Json) is not {Version:2} storedPolicy||
            ChapterIdentityPolicy.Serialize(storedPolicy)!=identityJson) return false;
        return SemanticJudge.VerifyRoleRaw(semantic,contract,body);
    }

    // Each selected predecessor is a genuine published version in the exact same original outline.
    // Inherited roles may not change identity spellings/ID, disappear, or reuse an earlier action ID.
    public static async Task<bool> ValidateRolePriorChainAsync(MuseSpaceDbContext db,Guid owner,Guid project,Guid outline,
        Guid chapter,int number,ChapterIdentityPolicy current,CancellationToken ct)
    {
        if((!LocalIdentityPolicyPin.RoleLifecycleMatches(owner,project,outline)&&!LocalIdentityPolicyPin.NativeRoleAuthority(owner,project,outline,chapter,number))||number is <1 or >8||
            current.Version!=2||!ChapterIdentityPolicy.Valid(current))return false;
        var all=await db.Chapters.AsNoTracking().Where(c=>c.StoryProjectId==project).OrderBy(c=>c.Number).ToListAsync(ct);
        if(all.Count!=number||all[^1].Id!=chapter||all[^1].Number!=number||all.Any(c=>c.StoryOutlineId!=outline)||
            !await NextChapterPlacement.VerifyRoleChildAsync(db,owner,project,outline,chapter,number,ct))return false;
        var roles=current.Characters.ToDictionary(c=>c.Id!,StringComparer.Ordinal);
        var actions=(current.RoleActions??[]).Select(a=>a.Id).ToHashSet(StringComparer.Ordinal);
        for(var i=0;i<number-1;i++)
        {
            var prev=all[i];
            if(prev.Number!=i+1||!await IsSelectedAsync(db,owner,project,outline,prev.Id,ct)||
               ChapterIdentityPolicy.Read(prev.IdentityPolicyJson) is not {Version:2} prior)return false;
            foreach(var c in prior.Characters)
            {
                if(!roles.TryGetValue(c.Id!,out var inherited)||inherited.Name!=c.Name||
                    !inherited.Aliases.SequenceEqual(c.Aliases)||!inherited.ForbiddenNames.SequenceEqual(c.ForbiddenNames)) return false;
            }
            if((prior.RoleActions??[]).Any(act=>!actions.Add(act.Id)))return false;
        }
        return true;
    }

    public static async Task<Guid?> ReadRoleSelectionIdAsync(MuseSpaceDbContext db,Guid owner,Guid project,Guid outline,
        Guid chapter,CancellationToken ct)
    {
        var selected=await db.Chapters.AsNoTracking().SingleOrDefaultAsync(c=>c.Id==chapter&&c.StoryProjectId==project&&c.StoryOutlineId==outline,ct);
        if(selected is null||ChapterIdentityPolicy.Read(selected.IdentityPolicyJson)?.Version!=2||
           (!LocalIdentityPolicyPin.RoleLifecycleMatches(owner,project,outline)&&!NativeFirstCaseApproval.IsRoleAdmission(owner,project,outline,chapter,selected.Number))||
           !await IsSelectedAsync(db,owner,project,outline,chapter,ct))return null;
        var raw=await (from c in db.Chapters.AsNoTracking()
            join q in db.ChapterDraftTraces.AsNoTracking() on c.LastDraftTaskId equals (Guid?)q.TaskId
            where c.Id==chapter&&c.StoryProjectId==project&&c.StoryOutlineId==outline select q.Payload).SingleOrDefaultAsync(ct);
        return raw is null?null:JsonSerializer.Deserialize<ChapterDraftTraceResponse>(raw,Json)?.DerivedPublication?.Id;
    }
    private static async Task<Chapter?> LockChapterAsync(MuseSpaceDbContext db, Guid project, Guid chapter, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM chapters WHERE "Id" = {chapter}
             AND "StoryProjectId" = {project} FOR UPDATE
            """, ct);
        return await db.Chapters.SingleOrDefaultAsync(c => c.StoryProjectId == project && c.Id == chapter, ct);
    }

    private static async Task<string?> ReadTraceAsync(MuseSpaceDbContext db, Guid task, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "TaskId" FROM chapter_draft_traces WHERE "TaskId" = {task} FOR UPDATE
            """, ct);
        return await db.ChapterDraftTraces.Where(t => t.TaskId == task).Select(t => t.Payload).SingleOrDefaultAsync(ct);
    }

    /// <summary>Publishes exactly one reviewed revision with its three sealed candidate sets in one database transaction.
    /// A replay, missing stages, earlier live writes or an ambiguous candidate remains unselected.</summary>
    public static async Task<AdoptDraftResponse?> AdoptAsync(MuseSpaceDbContext db,
        Guid author, Guid project, Guid chapterId, AdoptDraftRequest request, string adopterRole, CancellationToken ct)
    {
        if (request.OverrideExisting || request.ExpectedTaskId is not Guid taskId || taskId == Guid.Empty ||
            request.ExpectedChapterVersion is not uint version || version == 0 ||
            string.IsNullOrEmpty(request.ExpectedDraftHash) || request.ExpectedDraftHash.Length != 64 ||
            string.IsNullOrWhiteSpace(adopterRole) || adopterRole.Length > 63)
            return null;

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            // Runtime must be the dedicated deployment role, not a superuser or the writer.
            var role = await db.Database.SqlQuery<string>($"""
                SELECT current_user::text AS "Value" WHERE session_user=current_user
                AND EXISTS (SELECT 1 FROM pg_roles WHERE rolname=current_user AND NOT
                    (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls))
                AND NOT (has_database_privilege(current_database(),'CREATE')
                  OR EXISTS (SELECT 1 FROM pg_namespace AS n
                   WHERE n.nspname IN ('public','hangfire','memory') AND has_schema_privilege(n.oid,'CREATE')))
                """).SingleOrDefaultAsync(ct);
            if (!string.Equals(role, adopterRole, StringComparison.Ordinal)) return null;

            var chapter = await LockChapterAsync(db, project, chapterId, ct);
            if (chapter is null || chapter.Version != version || chapter.LastDraftTaskId != taskId ||
                string.IsNullOrWhiteSpace(chapter.DraftText) || !string.IsNullOrEmpty(chapter.FinalText)) return null;
            var hash = ChapterStoryText.Fingerprint(chapter.DraftText);
            if (!string.Equals(hash, request.ExpectedDraftHash, StringComparison.OrdinalIgnoreCase)) return null;
            if (chapter.Number > 1)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT "Id" FROM public.chapters WHERE "StoryProjectId" = {project}
                      AND "StoryOutlineId" = {chapter.StoryOutlineId} AND "Number" < {chapter.Number}
                     ORDER BY "Number", "Id" FOR SHARE
                    """, ct);
            if (!await db.StoryProjects.AsNoTracking().AnyAsync(x => x.Id == project && x.UserId == author, ct)) return null;

            var task = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId
                && t.UserId == author && t.ChapterId == chapterId && t.StoryProjectId == project && t.Provider == Provider
                && t.TaskType == BackgroundTaskType.ChapterDraftGeneration && t.Status == BackgroundTaskStatus.Completed
                && !t.PostProcessingPending && t.FailureCode == null && t.PostProcessingWarning == null && t.TraceWarning == null, ct);
            if (task is null) return null;
            var stored = await ReadTraceAsync(db, taskId, ct);
            if (stored is null) return null;
            var trace = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(stored, Json);
            var origin = new DraftOrigin(project, chapterId, taskId, chapter.StoryOutlineId, chapter.Number, hash);
            var roleLane=ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson)?.Version==2 || trace?.OriginalWriterProtocol==ChapterRoleTokenProtocol.Version || trace?.SummaryEvidence is not null;
            if(roleLane&&(!ValidRoleTrace(trace,chapter.ContractSnapshot,chapter.IdentityPolicyJson,chapter.DraftText,chapter.DraftSummary,author,project,origin.OutlineId,origin.Number)||
                !await ValidateRolePriorChainAsync(db,author,project,origin.OutlineId,chapter.Id,chapter.Number,ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson)!,ct))) return null;
            if (GenerationVersion(task.ChapterVersion) is not uint generationVersion
                || !NativeFirstCaseApproval.VerifyCompletedBudget(taskId,author,project,origin.OutlineId,chapterId,origin.Number,generationVersion)
                || !IsComplete(trace, origin, author, version) ||
                !ReadContractPins(trace, chapter.ContractSnapshot, origin, out var pinned) ||
                !await NativeFirstCaseApproval.VerifyRetainedContinuationSelectionsAsync(db,taskId,author,project,origin.OutlineId,origin.Number,pinned,true,ct) ||
                !DotLocalProofLedger.VerifyStages(trace!, author, project, origin.OutlineId, chapterId,
                    origin.Number, generationVersion, taskId, task.RequestId, pinned, roleLane) ||
                !await VerifyPreviouslySelectedAsync(db, author, project, origin.OutlineId, origin.Number, pinned, ct) ||
                !await SelectedEvidenceStillCurrentAsync(db, trace!.SelectedSourceEvidence, project, origin.OutlineId,
                    origin.Number, chapter.DraftText, pinned, ct)) return null;
            var staged = trace!.StagedDerived.ToDictionary(x => x.Step);
            var events = staged["events"].Payload.Deserialize<ChapterEvent[]>(Json)!;
            var facts = staged["facts"].Payload.Deserialize<CanonFact[]>(Json)!;
            var threads = staged["threads"].Payload.Deserialize<PlotThread[]>(Json)!;

            // This lane only proposes new rows. No existing manual, locked or automatic record is modified.
            if (!CandidatesMatch(origin, events, facts, threads)) return null;
            if (await db.ChapterEvents.AnyAsync(x => x.StoryProjectId == project && x.ChapterId == chapterId
                    && x.AuthorManaged != true, ct)) return null;
            var existingFacts = await db.CanonFacts.Where(x => x.StoryProjectId == project
                && x.StoryOutlineId == origin.OutlineId).Select(x => new { x.FactType, x.FactKey }).ToListAsync(ct);
            if (facts.Any(f => existingFacts.Any(x => x.FactType == f.FactType && x.FactKey == f.FactKey))) return null;
            var existingThreads = await db.PlotThreads.Where(x => x.StoryProjectId == project && x.OutlineId == origin.OutlineId)
                .Select(x => x.Title).ToListAsync(ct);
            if (threads.Any(t => existingThreads.Contains(t.Title, StringComparer.OrdinalIgnoreCase))) return null;

            db.ChapterEvents.AddRange(events);
            db.CanonFacts.AddRange(facts);
            db.PlotThreads.AddRange(threads);
            chapter.FinalText = chapter.DraftText;
            chapter.Status = ChapterStatus.Finalized;
            // One outer commit, and the actual final row version is captured after the single chapter write.
            await db.SaveChangesAsync(ct);

            trace.DerivedPublication = new(Guid.NewGuid(), author, project, origin.OutlineId, chapterId,
                origin.Number, taskId, version, chapter.Version, hash,
                Steps.ToDictionary(x => x, x => staged[x].PayloadHash), DateTime.UtcNow);
            var decision = JsonSerializer.Serialize(trace, Json);
            var changed = await db.ChapterDraftTraces.Where(t => t.TaskId == taskId && t.Payload == stored)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Payload, decision), ct);
            if (changed != 1) return null;
            await tx.CommitAsync(ct);
            return new AdoptDraftResponse
            {
                Adopted = true, DraftLength = chapter.DraftText.Length, PreviousFinalLength = 0,
                FinalLength = chapter.FinalText.Length, Status = (int)chapter.Status,
            };
        }
        finally
        {
            // Do not let a tracked object from a failed transaction flow into the ordinary fallback.
            db.ChangeTracker.Clear();
        }
    }

    public static async Task<bool> IsSelectedAsync(MuseSpaceDbContext db, Guid owner, Guid project, Guid outline,
        Guid chapterId, CancellationToken ct = default, uint? expectedVersion = null)
    {
        var current = await (from c in db.Chapters.AsNoTracking()
            join p in db.StoryProjects.AsNoTracking() on c.StoryProjectId equals p.Id
            join t in db.BackgroundTasks.AsNoTracking() on c.LastDraftTaskId equals (Guid?)t.Id
            join q in db.ChapterDraftTraces.AsNoTracking() on t.Id equals q.TaskId
            where c.Id == chapterId && p.Id == project && p.UserId == owner && c.StoryOutlineId == outline
                && c.Status == ChapterStatus.Finalized && c.FinalText != null && c.DraftText == c.FinalText
                && t.StoryProjectId == p.Id && t.ChapterId == c.Id && t.UserId == owner && t.Provider == Provider
                && t.TaskType == BackgroundTaskType.ChapterDraftGeneration && t.Status == BackgroundTaskStatus.Completed
                && !t.PostProcessingPending && t.FailureCode == null && t.PostProcessingWarning == null && t.TraceWarning == null
            select new { c.Number, c.Version, c.FinalText, c.DraftSummary, c.IdentityPolicyJson, c.ContractSnapshot, t.ChapterVersion, t.RequestId, Task = t.Id, q.Payload })
            .SingleOrDefaultAsync(ct);
        if (current is null || current.Version == 0 || string.IsNullOrWhiteSpace(current.FinalText) ||
            (expectedVersion.HasValue && current.Version != expectedVersion.Value)) return false;
        try
        {
            var origin = new DraftOrigin(project, chapterId, current.Task, outline, current.Number,
                ChapterStoryText.Fingerprint(current.FinalText));
            var trace = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(current.Payload, Json);
            var roleLane=ChapterIdentityPolicy.Read(current.IdentityPolicyJson)?.Version==2 || trace?.OriginalWriterProtocol==ChapterRoleTokenProtocol.Version || trace?.SummaryEvidence is not null;
            return GenerationVersion(current.ChapterVersion) is uint gen &&
                (!roleLane||(ValidRoleTrace(trace,current.ContractSnapshot,current.IdentityPolicyJson,current.FinalText,current.DraftSummary,owner,project,outline,current.Number)&&
                    await NextChapterPlacement.VerifyRoleChildAsync(db,owner,project,outline,chapterId,current.Number,ct)))&&
                NativeFirstCaseApproval.VerifyCompletedBudget(current.Task,owner,project,outline,chapterId,current.Number,gen) &&
                MatchesSelection(trace, origin, owner, current.Version) &&
                ReadContractPins(trace, current.ContractSnapshot, origin, out var pinned) &&
                await NativeFirstCaseApproval.VerifyRetainedContinuationSelectionsAsync(db,current.Task,owner,project,outline,origin.Number,pinned,false,ct) &&
                DotLocalProofLedger.VerifyStages(trace!, owner, project, outline, chapterId,
                    current.Number, gen, current.Task, current.RequestId, pinned, roleLane) &&
                await SourcesStillCurrentAsync(db, project, outline, current.Number, pinned, ct) &&
                await SelectedEvidenceStillCurrentAsync(db, trace!.SelectedSourceEvidence, project, outline,
                    current.Number, current.FinalText, pinned, ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false; // no fallback to unverified FinalText
        }
    }

    internal static async Task<bool> VerifyPreviouslySelectedAsync(MuseSpaceDbContext db, Guid owner, Guid project,
        Guid outline, int number, SelectedPredecessorPin[] pins, CancellationToken ct)
    {
        if (!await SourcesStillCurrentAsync(db, project, outline, number, pins, ct)) return false;
        foreach (var prior in pins)
            if (!await IsSelectedAsync(db, owner, project, outline, prior.ChapterId, ct)) return false;
        return true;
    }

    internal static async Task<bool> SelectedEvidenceStillCurrentAsync(MuseSpaceDbContext db,
        SelectedSourceEvidenceAudit? audit, Guid project, Guid outline, int number, string? candidate,
        SelectedPredecessorPin[] pins, CancellationToken ct)
    {
        if (number == 1) return audit is null && pins.Length == 0;
        if (audit?.Pin is not { } binding || string.IsNullOrWhiteSpace(candidate) || pins.Length != number - 1) return false;
        var p = pins[^1];
        var final = await db.Chapters.AsNoTracking().Where(c => c.Id == p.ChapterId && c.StoryProjectId == project &&
            c.StoryOutlineId == outline && c.Number == number - 1 && c.Version == p.Version &&
            c.Status == ChapterStatus.Finalized && c.LastDraftTaskId == p.TaskId)
            .Select(c => c.FinalText).SingleOrDefaultAsync(ct);
        return !string.IsNullOrWhiteSpace(final) &&
            SelectedSourceEvidenceValidator.Revalidate(audit, binding, candidate, final);
    }

    public static async Task<bool> CheckPinnedSourcesAsync(MuseSpaceDbContext db, Guid owner, Guid project,
        Guid outline, Guid chapter, int number, uint generationVersion, Guid task, CancellationToken ct = default)
    {
        try
        {
            var evidence = DotLocalProofLedger.ReadSources(owner, project, outline, chapter, number, generationVersion, task);
            return evidence is not null && await SourcesStillCurrentAsync(db, project, outline, number, evidence.Pins, ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or IOException
            or UnauthorizedAccessException or LocalDotHoldException) { return false; }
    }

    private static uint? GenerationVersion(long? version) =>
        version is > 0 and <= uint.MaxValue ? (uint)version.Value : null;

    private static bool ReadContractPins(ChapterDraftTraceResponse? trace, string? snapshot,
        DraftOrigin origin, out SelectedPredecessorPin[] pins)
    {
        pins = [];
        if (trace?.Contract is not { ValueKind: JsonValueKind.Object } saved || string.IsNullOrWhiteSpace(snapshot))
            return false;
        using var d = JsonDocument.Parse(snapshot);
        var actual = d.RootElement;
        // Same exact typed source list is required in both persisted snapshots and independent pre-writer receipt.
        if (!saved.TryGetProperty("selectedPredecessors", out var a) ||
            !actual.TryGetProperty("selectedPredecessors", out var b) ||
            a.ValueKind != JsonValueKind.Array || b.ValueKind != JsonValueKind.Array) return false;
        var persisted = a.Deserialize<SelectedPredecessorPin[]>(Json);
        if (!DotLocalProofLedger.SourceShape(persisted, origin.Number, origin.OutlineId) ||
            !persisted!.SequenceEqual(b.Deserialize<SelectedPredecessorPin[]>(Json) ?? [])) return false;
        foreach (var contract in new[] { saved, actual })
        {
            if (!contract.TryGetProperty("continuationSource", out var source)) return false;
            if (origin.Number == 1)
            {
                if (source.ValueKind != JsonValueKind.Null) return false;
            }
            else
            {
                var direct = source.Deserialize<ChapterContinuationSource>(Json);
                var previous = persisted[^1];
                if (direct is null || !direct.IsFinal || direct.ChapterId != previous.ChapterId
                    || direct.OutlineId != previous.OutlineId || direct.Number != previous.Number
                    || direct.TextHash != previous.FinalSha256) return false;
            }
        }
        pins = persisted;
        return true;
    }

    private static async Task<bool> SourcesStillCurrentAsync(MuseSpaceDbContext db, Guid project, Guid outline,
        int number, SelectedPredecessorPin[] pins, CancellationToken ct)
    {
        if (!DotLocalProofLedger.SourceShape(pins, number, outline)) return false;
        var prior = await db.Chapters.AsNoTracking().Where(c => c.StoryProjectId == project && c.StoryOutlineId == outline
            && c.Number < number).OrderBy(c => c.Number)
            .Select(c => new { c.Id, c.Number, c.Version, c.LastDraftTaskId, c.Status, c.FinalText, c.DraftText, c.DraftSummary })
            .ToListAsync(ct);
        if (prior.Count != pins.Length) return false;
        return prior.Zip(pins).All(z =>
        {
            var (a, p) = z;
            return a.Id == p.ChapterId && a.Number == p.Number && a.Version == p.Version && a.LastDraftTaskId == p.TaskId
                && a.Status == ChapterStatus.Finalized && !string.IsNullOrWhiteSpace(a.FinalText)
                && a.FinalText == a.DraftText && ChapterStoryText.Fingerprint(a.FinalText) == p.FinalSha256
                && !string.IsNullOrWhiteSpace(a.DraftSummary) && ChapterStoryText.Fingerprint(a.DraftSummary) == p.SummarySha256;
        });
    }

    internal static bool MatchesSelection(ChapterDraftTraceResponse? trace, DraftOrigin origin, Guid owner, uint actualVersion)
    {
        var d = trace?.DerivedPublication;
        return d is not null && d.Id != Guid.Empty && d.OwnerId == owner && d.ProjectId == origin.ProjectId &&
            d.OutlineId == origin.OutlineId && d.ChapterId == origin.ChapterId && d.ChapterNumber == origin.Number
            && d.TaskId == origin.TaskId && d.TextHash == origin.Hash && d.ReadyVersion != 0
            && d.SelectedVersion == actualVersion && actualVersion != 0 && actualVersion != d.ReadyVersion
            && d.StageHashes.Count == Steps.Length && StagesMatch(trace, origin, owner, d.ReadyVersion)
            && trace!.StagedDerived.All(x => d.StageHashes.TryGetValue(x.Step, out var h) && h == x.PayloadHash);
    }

    internal static bool IsComplete(ChapterDraftTraceResponse? trace, DraftOrigin origin, Guid owner, uint version)
        => trace?.DerivedPublication is null && StagesMatch(trace, origin, owner, version);

    private static bool StagesMatch(ChapterDraftTraceResponse? trace, DraftOrigin origin, Guid owner, uint version)
    {
        if (trace?.Contract is null || !origin.MatchesContract(trace.Contract) || trace.SavedTextHash != origin.Hash
            || trace.PostProcessing.Count != 0
            || trace.StagedDerived.Count != Steps.Length) return false;
        return Steps.All(step => trace.StagedDerived.Count(x => x.Step == step && x.OwnerId == owner &&
            x.ProjectId == origin.ProjectId && x.OutlineId == origin.OutlineId && x.ChapterId == origin.ChapterId
            && x.ChapterNumber == origin.Number && x.TaskId == origin.TaskId && x.ReadyVersion == version
            && x.TextHash == origin.Hash && x.Payload.ValueKind == JsonValueKind.Array
            && x.Payload.GetArrayLength() <= 80 && x.Payload.GetRawText().Length <= 256_000
            && Digest(x.Payload) == x.PayloadHash) == 1);
    }

    internal static bool CandidatesMatch(DraftOrigin origin, ChapterEvent[] events, CanonFact[] facts, PlotThread[] threads)
        => events.Select(e => e.Id).Distinct().Count() == events.Length &&
        facts.Select(e => e.Id).Distinct().Count() == facts.Length &&
        threads.Select(e => e.Id).Distinct().Count() == threads.Length &&
        facts.Select(f => (f.FactType, f.FactKey)).Distinct().Count() == facts.Length &&
        threads.Select(f => f.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count() == threads.Length &&
        events.All(e => e.Id != Guid.Empty && e.StoryProjectId == origin.ProjectId && e.StoryOutlineId == origin.OutlineId
           && e.ChapterId == origin.ChapterId && e.SourceTextHash == origin.Hash && e.SourceDraftTaskId == origin.TaskId
           && e.AuthorManaged == false && !string.IsNullOrWhiteSpace(e.EventText) && !string.IsNullOrWhiteSpace(e.EventType)) &&
        facts.All(e => e.Id != Guid.Empty && e.StoryProjectId == origin.ProjectId && e.StoryOutlineId == origin.OutlineId
           && e.SourceChapterId == origin.ChapterId && e.SourceTextHash == origin.Hash && !e.IsLocked && e.InvalidatedByChapterId is null
           && !string.IsNullOrWhiteSpace(e.FactKey) && !string.IsNullOrWhiteSpace(e.FactType) && !string.IsNullOrWhiteSpace(e.FactValue)) &&
        threads.All(e => e.Id != Guid.Empty && e.StoryProjectId == origin.ProjectId && e.OutlineId == origin.OutlineId
           && e.PlantedInChapterId == origin.ChapterId && e.ResolvedInChapterId is null && e.ResolvedInOutlineId is null
           && e.Status == ForeshadowingStatus.Introduced && !string.IsNullOrWhiteSpace(e.Title));
}
