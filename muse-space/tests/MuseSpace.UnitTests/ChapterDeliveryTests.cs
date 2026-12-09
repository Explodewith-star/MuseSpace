using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Application.Services.Export;
using MuseSpace.Application.Services.Story;
using MuseSpace.Contracts.Export;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Story;

namespace MuseSpace.UnitTests;

public sealed class ChapterDeliveryTests : IDisposable
{
    private readonly DirectoryInfo _storage = Directory.CreateTempSubdirectory("musespace-delivery-tests-");
    [Theory]
    [InlineData(ChapterStatus.AwaitingReview)]
    [InlineData(ChapterStatus.PartiallyProcessed)]
    public async Task AdoptingADraftPersistsFinalTextAndStatus(ChapterStatus initialStatus)
    {
        var chapter = new Chapter { DraftText = "Manual draft", Status = initialStatus, StoryProjectId = Guid.NewGuid() };
        var settings = Options.Create(new DataOptions { BasePath = _storage.FullName });
        var chapters = new JsonChapterRepository(settings);
        await chapters.SaveAsync(chapter.StoryProjectId, chapter);
        var service = new ChapterAppService(chapters, null!, new JsonCharacterRepository(settings));

        var (result, failure) = await service.AdoptDraftAsync(chapter.StoryProjectId, chapter.Id, overrideExisting: false);

        Assert.Null(failure);
        Assert.Equal((int)ChapterStatus.Finalized, result?.Status);
        var saved = await chapters.GetByIdAsync(chapter.StoryProjectId, chapter.Id);
        Assert.Equal(ChapterStatus.Finalized, saved?.Status);
        Assert.Equal(chapter.DraftText, saved?.FinalText);
    }

    [Fact]
    public async Task ExportIncludesHistoricalFinalTextAndReportsUnpublishedChapters()
    {
        var settings = Options.Create(new DataOptions { BasePath = _storage.FullName });
        var projects = new JsonStoryProjectRepository(settings);
        var chapters = new JsonChapterRepository(settings);
        var project = new StoryProject { Name = "Export fixture" };
        await projects.SaveAsync(project);
        var outlineId = Guid.NewGuid();
        var legacy = new Chapter
        {
            StoryProjectId = project.Id, StoryOutlineId = outlineId, Number = 1,
            Status = ChapterStatus.AwaitingReview, FinalText = "Saved final text",
        };
        await chapters.SaveAsync(project.Id, legacy);
        await chapters.SaveAsync(project.Id, new Chapter
        {
            StoryProjectId = project.Id, StoryOutlineId = outlineId, Number = 2,
            Status = ChapterStatus.Finalized, DraftText = "Unpublished draft",
        });
        var export = new ChapterExportService(projects, chapters);
        var options = new ChapterExportOptions { StoryOutlineId = outlineId };

        var first = Assert.IsType<ChapterExportResult>(await export.ExportAsync(project.Id, options));
        var repeated = Assert.IsType<ChapterExportResult>(await export.ExportAsync(project.Id, options));
        Assert.Equal(first.Preview!.Version, repeated.Preview!.Version);
        Assert.Equal(2, first.Preview.TotalCount);
        Assert.Equal(1, first.Preview.ChapterCount);
        Assert.Equal(2, Assert.Single(first.Preview.Skipped).Number);
        var body = Encoding.UTF8.GetString(first.Content);
        Assert.Contains("Saved final text", body);
        Assert.DoesNotContain("Unpublished draft", body);

        legacy.FinalText = "Edited final text";
        await chapters.SaveAsync(project.Id, legacy);
        var changed = Assert.IsType<ChapterExportResult>(await export.ExportAsync(project.Id, options));
        Assert.NotEqual(first.Preview.Version, changed.Preview!.Version);
    }

    [Fact]
    public async Task DraftCommitKeepsManualChangesMadeAfterSubmission()
    {
        var chapter = new Chapter { StoryProjectId = Guid.NewGuid(), DraftText = "Manual edits", Version = 10 };
        var repository = new JsonChapterRepository(Options.Create(new DataOptions { BasePath = _storage.FullName }));
        await repository.SaveAsync(chapter.StoryProjectId, chapter);
        var step = new CommitStep(repository, NullLogger<CommitStep>.Instance);
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract { ProjectId = chapter.StoryProjectId, ChapterId = chapter.Id },
            ExpectedChapterVersion = 9,
            DraftValidated = true,
            DraftText = "Outdated model result",
        };

        Assert.False(await step.ExecuteAsync(context, CancellationToken.None));
        Assert.Equal("CHAPTER_CHANGED", context.FailureCode);
        var saved = await repository.GetByIdAsync(chapter.StoryProjectId, chapter.Id);
        Assert.Equal("Manual edits", saved?.DraftText);
    }

    [Fact]
    public async Task PipelineReportsTimeoutAlongsideTheFailingStage()
    {
        var stages = new List<string>();
        var pipeline = new DraftPipeline([new TimeoutStep()], NullLogger<DraftPipeline>.Instance);
        var context = await pipeline.RunAsync(new DraftPipelineContext
        {
            ReportStageAsync = (stage, _) => { stages.Add(stage); return Task.CompletedTask; },
        }, CancellationToken.None);

        Assert.Equal(DraftState.Failed, context.State);
        Assert.Equal("MODEL_TIMEOUT", context.FailureCode);
        Assert.Equal("LlmGenerate", Assert.Single(stages));
    }

    public void Dispose() => _storage.Delete(recursive: true);

    private sealed class TimeoutStep : IDraftPipelineStep
    {
        public string Name => "LlmGenerate";
        public int Order => 1;
        public Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct) =>
            throw new TimeoutException();
    }
}
