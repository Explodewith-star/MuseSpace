using Hangfire.Common;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Hangfire;

// Match the persisted Hangfire type, method and typed owner argument. Other
// arguments may contain project IDs in prompts or draft text.
public sealed class ProjectJobOwnershipFilter(IServiceScopeFactory scopeFactory)
    : JobFilterAttribute, IServerFilter, IApplyStateFilter
{
    internal const string CleanupReason = "Project job target has been deleted.";

    internal const string OrphanJobsSql = """
        SELECT j.id AS "Id", j.statename AS "State"
        FROM hangfire.job j
        CROSS JOIN LATERAL (
            SELECT split_part(coalesce(j.invocationdata->>'t', j.invocationdata->>'Type'), ',', 1) AS type_name,
                   coalesce(j.invocationdata->>'m', j.invocationdata->>'Method') AS method_name
        ) job
        CROSS JOIN LATERAL (
            SELECT CASE
                WHEN job.type_name IN ('MuseSpace.Infrastructure.Jobs.ChunkNovelJob',
                                       'MuseSpace.Infrastructure.Jobs.EmbedNovelJob',
                                       'MuseSpace.Infrastructure.Jobs.ExtractNovelAssetsJob',
                                       'MuseSpace.Infrastructure.Jobs.NovelEndingSummaryJob')
                     AND job.method_name = 'ExecuteAsync' THEN 'novel'
                WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.BatchChapterDraftJob'
                     AND job.method_name = 'ExecuteAsync' THEN 'batch'
                WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.RegenerateOutlineVolumeJob'
                     AND job.method_name = 'ExecuteAsync' THEN 'suggestion'
                WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.ChapterDraftJob'
                     AND job.method_name IN ('ExecuteAsync', 'ExecuteTrackedAsync', 'ExecuteBlankFirstChapterV1Async',
                                           'ExecuteApprovedBlankFirstChapterV2Async', 'ExecuteApprovedSelectedChapterTwoV1Async') THEN 'project'
                WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.ChapterPlanEnrichJob'
                     AND job.method_name IN ('ExecuteByOutlineAsync', 'ExecuteByChapterAsync') THEN 'project'
                WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.ExtractNovelAssetsJob'
                     AND job.method_name = 'ExecuteSingleAsync' THEN 'project'
                WHEN job.method_name = 'ExecuteAsync' AND job.type_name IN (
                    'MuseSpace.Infrastructure.Jobs.CanonConflictCheckJob',
                    'MuseSpace.Infrastructure.Jobs.CanonFactExtractionJob',
                    'MuseSpace.Infrastructure.Jobs.ChapterAutoPlanJob',
                    'MuseSpace.Infrastructure.Jobs.ChapterDraftPostProcessingJob',
                    'MuseSpace.Infrastructure.Jobs.ChapterDraftRevisionJob',
                    'MuseSpace.Infrastructure.Jobs.ChapterEventExtractionJob',
                    'MuseSpace.Infrastructure.Jobs.CharacterConsistencyCheckJob',
                    'MuseSpace.Infrastructure.Jobs.ConsistencyCheckJob',
                    'MuseSpace.Infrastructure.Jobs.DuplicateEventCheckJob',
                    'MuseSpace.Infrastructure.Jobs.OutlineAdjustJob',
                    'MuseSpace.Infrastructure.Jobs.OutlinePlanJob',
                    'MuseSpace.Infrastructure.Jobs.PlotThreadTrackingJob',
                    'MuseSpace.Infrastructure.Jobs.ProjectSummaryJob',
                    'MuseSpace.Infrastructure.Jobs.StyleConsistencyCheckJob') THEN 'project'
                END AS owner_type,
                trim(both '"' from j.arguments->>CASE
                    WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.ChapterDraftJob'
                         AND job.method_name IN ('ExecuteTrackedAsync', 'ExecuteBlankFirstChapterV1Async', 'ExecuteApprovedBlankFirstChapterV2Async', 'ExecuteApprovedSelectedChapterTwoV1Async') THEN 1 ELSE 0 END) AS owner_argument,
                trim(both '"' from j.arguments->>CASE
                    WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.ChapterDraftJob'
                         AND job.method_name IN ('ExecuteTrackedAsync', 'ExecuteBlankFirstChapterV1Async', 'ExecuteApprovedBlankFirstChapterV2Async', 'ExecuteApprovedSelectedChapterTwoV1Async') THEN 2
                    WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.ChapterDraftJob'
                         AND job.method_name = 'ExecuteAsync' THEN 1
                    WHEN job.type_name = 'MuseSpace.Infrastructure.Jobs.ChapterPlanEnrichJob'
                         AND job.method_name = 'ExecuteByChapterAsync' THEN 1
                    WHEN job.method_name = 'ExecuteAsync' AND job.type_name IN (
                        'MuseSpace.Infrastructure.Jobs.CanonConflictCheckJob',
                        'MuseSpace.Infrastructure.Jobs.CanonFactExtractionJob',
                        'MuseSpace.Infrastructure.Jobs.ChapterAutoPlanJob',
                        'MuseSpace.Infrastructure.Jobs.ChapterDraftPostProcessingJob',
                        'MuseSpace.Infrastructure.Jobs.ChapterDraftRevisionJob',
                        'MuseSpace.Infrastructure.Jobs.ChapterEventExtractionJob',
                        'MuseSpace.Infrastructure.Jobs.DuplicateEventCheckJob',
                        'MuseSpace.Infrastructure.Jobs.PlotThreadTrackingJob',
                        'MuseSpace.Infrastructure.Jobs.StyleConsistencyCheckJob') THEN 1
                END) AS chapter_argument
        ) target
        CROSS JOIN LATERAL (
            SELECT CASE WHEN target.owner_argument ~* '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$'
                        THEN target.owner_argument::uuid END AS id,
                   CASE WHEN target.chapter_argument ~* '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$'
                        THEN target.chapter_argument::uuid END AS chapter_id
        ) owner
        WHERE owner.id IS NOT NULL
          AND j.statename IS DISTINCT FROM 'Deleted'
          AND CASE target.owner_type
              WHEN 'project' THEN NOT EXISTS (SELECT FROM public.story_projects p WHERE p."Id" = owner.id)
                  OR (owner.chapter_id IS NOT NULL AND NOT EXISTS (
                      SELECT FROM public.chapters c WHERE c."Id" = owner.chapter_id AND c."StoryProjectId" = owner.id))
              WHEN 'novel' THEN NOT EXISTS (SELECT FROM public.novels n WHERE n."Id" = owner.id)
              WHEN 'batch' THEN NOT EXISTS (SELECT FROM public.chapter_batch_draft_runs b WHERE b."Id" = owner.id)
              WHEN 'suggestion' THEN NOT EXISTS (SELECT FROM public.agent_suggestions s WHERE s."Id" = owner.id)
              ELSE false
          END
        """;

    // EF treats braces in the SQL as format placeholders. Here they are
    // PostgreSQL regular-expression quantifiers.
    private static readonly string EfOrphanJobsSql = OrphanJobsSql
        .Replace("{", "{{", StringComparison.Ordinal)
        .Replace("}", "}}", StringComparison.Ordinal);

    internal static IQueryable<OrphanProjectJob> Query(MuseSpaceDbContext db) =>
        db.Database.SqlQueryRaw<OrphanProjectJob>(EfOrphanJobsSql);

    public void OnPerforming(PerformingContext context)
    {
        if (context.BackgroundJob.Job.Type.Namespace != "MuseSpace.Infrastructure.Jobs"
            || !long.TryParse(context.BackgroundJob.Id, out var id))
            return;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MuseSpaceDbContext>();
        if (Query(db).Any(job => job.Id == id))
            context.Canceled = true;
    }

    public void OnPerformed(PerformedContext context) { }

    public void OnStateApplied(ApplyStateContext context, IWriteOnlyTransaction transaction)
    {
        if (context.NewState is DeletedState { Reason: CleanupReason })
            context.JobExpirationTimeout = TimeSpan.FromSeconds(1);
    }

    public void OnStateUnapplied(ApplyStateContext context, IWriteOnlyTransaction transaction) { }

    internal sealed class OrphanProjectJob
    {
        public long Id { get; set; }
        public string? State { get; set; }
    }
}
