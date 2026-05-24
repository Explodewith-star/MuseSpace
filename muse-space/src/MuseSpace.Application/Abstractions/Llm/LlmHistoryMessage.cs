namespace MuseSpace.Application.Abstractions.Llm;

/// <summary>
/// 多轮对话历史条目（传入 LLM 的 messages[] 历史记录）。
/// </summary>
public record LlmHistoryMessage(string Role, string Content);
