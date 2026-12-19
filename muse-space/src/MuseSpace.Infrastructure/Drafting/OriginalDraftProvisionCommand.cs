using System.Data;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;

namespace MuseSpace.Infrastructure.Drafting;

// Local operator mode only; not registered in the web service or job host.
public static class OriginalDraftProvisionCommand
{
    private static string? E(string key) => Environment.GetEnvironmentVariable(key);
    private static bool Hash(string? s) => s is {Length: 64} && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && s.Any(c=>c!='0');
    private static ProtectedOriginalDraftPostgres? Scoped(NpgsqlConnectionStringBuilder dsn) =>
        ProtectedOriginalDraftPostgres.Read(dsn, E("MUSESPACE_PROVISION_TLS_HOST"), E("MUSESPACE_PROVISION_TLS_PORT"),
            E("MUSESPACE_PROVISION_TLS_ROOT_CERTIFICATE_PATH"), E("MUSESPACE_PROVISION_TLS_ROOT_CERTIFICATE_SHA256"));

    public static async Task<bool> RunAsync(CancellationToken ct)
    {
        if (E("MUSESPACE_ENABLE_ORIGINAL_DRAFT_PROVISION") != "1") return false;
        var a = ApprovedBlankFirstChapter.ReadConfiguredForOriginalDraft();
        var model = E("MUSESPACE_PROVISION_MODEL"); var target = E("MUSESPACE_PROVISION_TARGET");
        var proof = E("MUSESPACE_PROVISION_ROUTE_SHA256"); var credential = E("MUSESPACE_PROVISION_CREDENTIAL_SHA256");
        if (a is not { IsOriginalDraftTrial:true } || !Hash(proof) || !Hash(credential) ||
            model is not { Length: >0 and <=150 } || !model.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.') ||
            target is not ("https://api.deepseek.com/chat/completions" or "https://api.deepseek.com/v1/chat/completions") ||
            !Guid.TryParseExact(E("MUSESPACE_PROVISION_STORAGE_ID"),"D",out var storage) || storage==Guid.Empty ||
            !Guid.TryParseExact(E("MUSESPACE_PROVISION_BATCH_ID"),"D",out var batch) || batch==Guid.Empty) return false;
        var app=new NpgsqlConnectionStringBuilder(E("MUSESPACE_PROVISION_APP_DSN") ?? "");
        var meter=new NpgsqlConnectionStringBuilder(E("MUSESPACE_PROVISION_METER_READER_DSN") ?? "");
        if (string.Equals(app.Database,meter.Database,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(app.Username,meter.Username,StringComparison.OrdinalIgnoreCase) ||
            Scoped(app) is not { } scopedApp || Scoped(meter) is not { } scopedMeter) return false;
        await using var appSource=scopedApp.CreateDataSource();
        var options=new DbContextOptionsBuilder<MuseSpaceDbContext>().UseNpgsql(appSource.Source,o=>o.UseVector()).Options;
        await using var db=new MuseSpaceDbContext(options);
        await using var meterSource=scopedMeter.CreateDataSource();
        // Read-only role must not also be able to claim/settle credits or write meter tables.
        await using var conn=await meterSource.Source.OpenConnectionAsync(ct);
        await using (var role=new NpgsqlCommand("""
            SELECT has_function_privilege(current_user,'first_case_meter.read_one_writer(uuid,uuid,text,uuid,uuid,uuid,uuid,uuid,text,text,text,text)','execute')
            AND NOT has_function_privilege(current_user,'first_case_meter.begin_intent(uuid,uuid,text,jsonb)','execute')
            AND NOT has_function_privilege(current_user,'first_case_meter.record_receipt(uuid,uuid,text,jsonb,uuid,integer,integer,text)','execute')
            AND NOT has_table_privilege(current_user,'first_case_meter.grant_one','INSERT,UPDATE,DELETE,TRUNCATE')
            AND NOT has_table_privilege(current_user,'first_case_meter.intent','INSERT,UPDATE,DELETE,TRUNCATE')
            """,conn))
            if (await role.ExecuteScalarAsync(ct) is not true) return false;
        var tracker=new ChapterDraftTracker(db);
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        // Lock just the pinned target, never generic history or manuscript columns.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT 1 FROM public.story_projects WHERE "Id"={a.ProjectId} FOR UPDATE;
            SELECT 1 FROM public.outline_chains WHERE "Id"={a.BranchId} FOR SHARE;
            SELECT 1 FROM public.story_outlines WHERE "Id"={a.OutlineId} FOR SHARE;
            SELECT 1 FROM public.chapters WHERE "Id"={a.ChapterId} FOR SHARE
            """,ct);
        var o=await db.StoryOutlines.AsNoTracking().Where(o=>o.StoryProjectId==a.ProjectId && o.IsDefault)
            .Select(o=>new {o.Id,o.ChainIndex,o.UpdatedAt}).SingleOrDefaultAsync(ct);
        var owner=await db.StoryProjects.AsNoTracking().Where(p=>p.Id==a.ProjectId).Select(p=>p.UserId).SingleOrDefaultAsync(ct);
        if (owner is not Guid who || o is not { ChainIndex:1 } || o.Id!=a.OutlineId ||
            !a.TargetsMaterialStatus(who,a.ProjectId,a.BranchId,o.Id,a.ChapterId) ||
            !a.MaterialVersionsMatch(1,o.UpdatedAt,a.ChapterVersion) || !await a.TargetMatchesAsync(db,ct)) return false;
        var binding=new ProtectedBlankScope(a.RunId,a.TaskId,who,a.ProjectId,a.ChapterId,a.Sha256);
        var grant=await ConfiguredOriginalDraftTrialRoute.ReadGrantAsync(conn,binding,storage,batch,proof!,model,target,credential!,ct);
        if (grant is not {MaxOutput: >0 and <=20000} || grant.Value.Until<=DateTimeOffset.UtcNow ||
            ApprovedBlankFirstChapter.ReadConfiguredForOriginalDraft()?.Sha256!=a.Sha256) return false;
        var (row,_)=await tracker.CreateAsync(a.TaskChapter(),who,a.RequestId,ct,a.TaskId,BackgroundTaskType.ApprovedBlankOriginalDraft);
        if (!Matches(row) || grant.Value.Until <= DateTimeOffset.UtcNow) return false;
        try { await tx.CommitAsync(ct); }
        catch { // Ambiguous commit: only the original task may be read; no submission/retry.
            await using var check=new MuseSpaceDbContext(options);
            var prior=await new ChapterDraftTracker(check).FindAsync(a.ProjectId,a.ChapterId,a.TaskId,ct);
            return prior!=null && Matches(prior);
        }
        return true;
        bool Matches(BackgroundTaskRecord row) => a.MatchesTask(row,a.RunId,a.Sha256) && row.Status==BackgroundTaskStatus.Pending &&
            row.HangfireJobId==null && row.StartedAt==null && row.FinishedAt==null && row.CandidateText==null &&
            row.FailureCode==null && row.ErrorMessage==null && row.Provider==null && row.Model==null &&
            !row.PostProcessingPending && row.Progress==0 && row.CreatedAt<=DateTime.UtcNow && row.CreatedAt>DateTime.UtcNow-ChapterDraftTracker.QueueTimeout;
    }
}
