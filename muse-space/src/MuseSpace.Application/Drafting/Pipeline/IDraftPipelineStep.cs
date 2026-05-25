namespace MuseSpace.Application.Drafting.Pipeline;

/// <summary>
/// RE S2-1: Pipeline 步骤接口。
/// 每个步骤负责单一职责：填充上下文、调用 LLM、验证、修复等。
/// 通过 Scrutor 自动扫描注册。
/// </summary>
public interface IDraftPipelineStep
{
    /// <summary>步骤名称（用于日志和诊断）</summary>
    string Name { get; }

    /// <summary>执行顺序（升序）</summary>
    int Order { get; }

    /// <summary>是否在当前上下文中激活（默认 true）</summary>
    bool ShouldExecute(DraftPipelineContext context) => true;

    /// <summary>
    /// 执行步骤。
    /// 返回 true 继续 Pipeline，返回 false 中止 Pipeline。
    /// </summary>
    Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct);
}
