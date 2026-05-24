namespace MuseSpace.Application.Abstractions.Llm;

public interface ILlmClient
{
    /// <summary>单轮对话（现有，保持不变）。</summary>
    Task<LlmChatResult> ChatAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 多轮对话流式接口，逐 token yield。
    /// 适用于创作引导 Agent 等需要实时打字效果的场景。
    /// </summary>
    IAsyncEnumerable<string> ChatWithHistoryStreamAsync(
        string systemPrompt,
        IReadOnlyList<LlmHistoryMessage> history,
        string userMessage,
        CancellationToken cancellationToken = default);
}
