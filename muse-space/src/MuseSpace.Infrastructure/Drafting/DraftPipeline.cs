using System.Diagnostics;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>
/// RE S2-1: Pipeline 执行器。
/// 按 Order 排序执行所有注册的 IDraftPipelineStep，
/// 任何步骤返回 false 或 ShouldAbort=true 则中止。
/// </summary>
public sealed class DraftPipeline
{
    private readonly IEnumerable<IDraftPipelineStep> _steps;
    private readonly ILogger<DraftPipeline> _logger;

    public DraftPipeline(IEnumerable<IDraftPipelineStep> steps, ILogger<DraftPipeline> logger)
    {
        _steps = steps.OrderBy(s => s.Order);
        _logger = logger;
    }

    /// <summary>执行完整 Pipeline</summary>
    public async Task<DraftPipelineContext> RunAsync(DraftPipelineContext context, CancellationToken ct)
    {
        _logger.LogInformation("Pipeline 启动 | 章节 {ChapterId}", context.ChapterId);

        foreach (var step in _steps)
        {
            ct.ThrowIfCancellationRequested();

            if (context.ShouldAbort)
            {
                _logger.LogWarning("Pipeline 中止(ShouldAbort) | Reason={Reason}", context.AbortReason);
                break;
            }

            if (!step.ShouldExecute(context))
            {
                _logger.LogDebug("Step [{Order}] {Name} 跳过", step.Order, step.Name);
                continue;
            }

            _logger.LogDebug("Step [{Order}] {Name} 开始", step.Order, step.Name);
            var sw = Stopwatch.StartNew();

            bool continueNext;
            try
            {
                continueNext = await step.ExecuteAsync(context, ct);
            }
            catch (OperationCanceledException)
            {
                context.State = DraftState.Failed;
                _logger.LogWarning("Pipeline 被取消 | Step={Name}", step.Name);
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                context.StepTimings[step.Name] = sw.ElapsedMilliseconds;
                context.State = DraftState.Failed;
                _logger.LogError(ex, "Step [{Order}] {Name} 异常", step.Order, step.Name);
                return context;
            }

            sw.Stop();
            context.StepTimings[step.Name] = sw.ElapsedMilliseconds;
            _logger.LogDebug("Step [{Order}] {Name} 完成 ({Ms}ms) → continue={Continue}",
                step.Order, step.Name, sw.ElapsedMilliseconds, continueNext);

            if (!continueNext)
            {
                _logger.LogWarning("Pipeline 中止 | Step={Name}, State={State}",
                    step.Name, context.State);
                return context;
            }
        }

        if (context.State != DraftState.Failed)
            context.State = DraftState.Completed;

        _logger.LogInformation("Pipeline 完成 | ChapterId={ChapterId}, State={State}, Timings={Timings}",
            context.ChapterId, context.State,
            string.Join(", ", context.StepTimings.Select(kv => $"{kv.Key}={kv.Value}ms")));

        return context;
    }
}
