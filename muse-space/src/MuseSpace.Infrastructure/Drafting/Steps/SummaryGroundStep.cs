using Microsoft.Extensions.Logging;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S3-5 (Order=80): DraftSummary 事实性校验。
/// 在 CommitStep 之前确保摘要与实际草稿内容一致。
/// </summary>
public sealed class SummaryGroundStep : IDraftPipelineStep
{
    public string Name => "SummaryGround";
    public int Order => 80;

    private readonly DraftSummaryGrounder _grounder;
    private readonly ILogger<SummaryGroundStep> _logger;

    public SummaryGroundStep(DraftSummaryGrounder grounder, ILogger<SummaryGroundStep> logger)
    {
        _grounder = grounder;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
        => !string.IsNullOrWhiteSpace(context.DraftText)
           && !string.IsNullOrWhiteSpace(context.DraftSummary)
           && !context.ShouldAbort;

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        context.State = DraftState.Summarizing;

        var grounded = await _grounder.GroundAsync(
            context.DraftText!, context.DraftSummary!, ct);

        if (grounded != context.DraftSummary)
        {
            _logger.LogInformation("DraftSummary 被校正");
            context.DraftSummary = grounded;
        }

        return true;
    }
}
