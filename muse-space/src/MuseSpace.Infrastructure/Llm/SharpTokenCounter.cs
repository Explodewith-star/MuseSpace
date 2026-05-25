using MuseSpace.Application.Abstractions.Llm;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>
/// RE S1-1: 基于 SharpToken 的精确 BPE Token 计数器。
/// </summary>
public sealed class SharpTokenCounter : ITokenCounter
{
    // 默认使用 cl100k_base 编码（GPT-4/GPT-4o/Claude 3.x 兼容）
    private readonly SharpToken.GptEncoding _encoding = SharpToken.GptEncoding.GetEncoding("cl100k_base");

    public int CountTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return _encoding.Encode(text).Count;
    }
}
