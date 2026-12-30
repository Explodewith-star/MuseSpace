namespace MuseSpace.Domain.Enums;

/// <summary>生成任务恢复状态机（单向转移，落库于 background_tasks.RecoveryState）。</summary>
public enum GenerationTaskState
{
    Queued,
    Running,
    AwaitingConfirmation,
    SavedResult,
    FailedRetryable,
    FailedTerminal,
    Abandoned,
}

public static class GenerationTaskStateMachine
{
    private static readonly Dictionary<GenerationTaskState, GenerationTaskState[]> Allowed = new()
    {
        [GenerationTaskState.Queued] = [GenerationTaskState.Running, GenerationTaskState.FailedRetryable, GenerationTaskState.Abandoned],
        [GenerationTaskState.Running] = [GenerationTaskState.AwaitingConfirmation, GenerationTaskState.SavedResult, GenerationTaskState.FailedRetryable, GenerationTaskState.FailedTerminal],
        [GenerationTaskState.AwaitingConfirmation] = [GenerationTaskState.SavedResult, GenerationTaskState.FailedTerminal, GenerationTaskState.Abandoned],
        [GenerationTaskState.SavedResult] = [GenerationTaskState.AwaitingConfirmation],
        [GenerationTaskState.FailedRetryable] = [GenerationTaskState.Abandoned, GenerationTaskState.FailedTerminal, GenerationTaskState.SavedResult],
        [GenerationTaskState.FailedTerminal] = [],
        [GenerationTaskState.Abandoned] = [],
    };

    public static bool CanTransition(GenerationTaskState from, GenerationTaskState to)
        => from == to || Allowed.GetValueOrDefault(from, []).Contains(to);
}
