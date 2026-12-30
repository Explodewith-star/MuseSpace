using MuseSpace.Application.Services.Story;
using MuseSpace.Contracts.Outlines;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Domain.Entities;

namespace MuseSpace.UnitTests;

/// <summary>卷信息保留 + 四操作状态机/幂等键。</summary>
public sealed class VolumeAndRecoveryTests
{
    [Fact]
    public void VolumesRoundTripPreservesTitleAndTheme()
    {
        var json = StoryOutlineAppService.SerializeVolumes([
            new OutlineVolumeDto { Number = 1, Title = "卷一·亲领", Theme = "替亡者送最后一句话", ChapterStart = 1, ChapterEnd = 24 },
            new OutlineVolumeDto { Number = 2, Title = "卷二·夜渡", Theme = "渡口规则反噬", ChapterStart = 25, ChapterEnd = 48 },
        ]);
        var back = StoryOutlineAppService.DeserializeVolumes(json);
        Assert.Equal(2, back.Count);
        Assert.Equal("卷二·夜渡", back[1].Title);
        Assert.Equal("渡口规则反噬", back[1].Theme);
        Assert.Equal(48, back[1].ChapterEnd);
    }

    [Fact]
    public void ParseVolumesFromTextAndOldDataCompatible()
    {
        var json = StoryOutlineAppService.ParseVolumesFromText("第一卷 风起 theme：主角觉醒\n第二卷 夜渡 主题：规则反噬");
        var volumes = StoryOutlineAppService.DeserializeVolumes(json);
        Assert.Equal(2, volumes.Count);
        Assert.Contains("主角觉醒", volumes[0].Theme);
        Assert.Empty(StoryOutlineAppService.DeserializeVolumes(null));
        Assert.Null(StoryOutlineAppService.ParseVolumesFromText("没有卷信息的大纲概要"));
    }

    [Fact]
    public void StateMachineIsOneWay()
    {
        Assert.True(GenerationTaskStateMachine.CanTransition(GenerationTaskState.FailedRetryable, GenerationTaskState.Abandoned));
        Assert.True(GenerationTaskStateMachine.CanTransition(GenerationTaskState.AwaitingConfirmation, GenerationTaskState.SavedResult));
        Assert.False(GenerationTaskStateMachine.CanTransition(GenerationTaskState.FailedTerminal, GenerationTaskState.Queued));
        Assert.False(GenerationTaskStateMachine.CanTransition(GenerationTaskState.Abandoned, GenerationTaskState.Running));
        Assert.False(GenerationTaskStateMachine.CanTransition(GenerationTaskState.SavedResult, GenerationTaskState.FailedRetryable));
    }

    [Fact]
    public void IdempotencyKeyBindsChapterAttemptAndInput()
    {
        var chapter = new Chapter { Goal = "入梦", Summary = "亲领", MustIncludePoints = ["木牌"] };
        var id = Guid.NewGuid();
        var k1 = TaskRecoveryService.IdempotencyKeyFor(id, 2, chapter);
        Assert.Equal(k1, TaskRecoveryService.IdempotencyKeyFor(id, 2, chapter));
        Assert.NotEqual(k1, TaskRecoveryService.IdempotencyKeyFor(id, 3, chapter));
        chapter.Goal = "改目标";
        Assert.NotEqual(k1, TaskRecoveryService.IdempotencyKeyFor(id, 2, chapter));
    }

    [Fact]
    public void DeriveStatesForFailureShapes()
    {
        var chapter = new Chapter();
        Assert.Equal(GenerationTaskState.FailedRetryable,
            TaskRecoveryService.Derive(new BackgroundTaskRecord { Status = BackgroundTaskStatus.Failed }, chapter));
        Assert.Equal(GenerationTaskState.AwaitingConfirmation,
            TaskRecoveryService.Derive(new BackgroundTaskRecord { Status = BackgroundTaskStatus.Failed, CandidateText = "已存候选" }, chapter));
        Assert.Equal(GenerationTaskState.Running,
            TaskRecoveryService.Derive(new BackgroundTaskRecord { Status = BackgroundTaskStatus.Running }, chapter));
        Assert.Equal(GenerationTaskState.Abandoned,
            TaskRecoveryService.Derive(new BackgroundTaskRecord { Status = BackgroundTaskStatus.Failed, AbandonedByAuthor = true }, chapter));
    }
}
