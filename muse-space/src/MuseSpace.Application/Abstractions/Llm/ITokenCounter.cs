namespace MuseSpace.Application.Abstractions.Llm;

/// <summary>
/// RE S1-1: Token 计数器抽象。用于 TokenBudget 精确分配各 Prompt 段落预算。
/// </summary>
public interface ITokenCounter
{
    /// <summary>计算文本的 Token 数量</summary>
    int CountTokens(string text);
}
