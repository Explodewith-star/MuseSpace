using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-3 (Order=20): 根据模型上下文窗口创建 TokenBudget，挂载到 Context。
/// </summary>
public sealed class TokenBudgetStep : IDraftPipelineStep
{
    public string Name => "TokenBudget";
    public int Order => 20;

    public Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        // 当前默认使用 128K 窗口（GPT-4o / Claude 3.x 级别）
        // 后续可从 LlmProviderSelector 动态获取模型窗口大小
        context.Budget = TokenBudget.CreateDefault();
        return Task.FromResult(true);
    }
}
