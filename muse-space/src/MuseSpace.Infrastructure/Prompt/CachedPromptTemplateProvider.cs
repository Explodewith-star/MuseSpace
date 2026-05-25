using Microsoft.Extensions.Caching.Memory;
using MuseSpace.Application.Abstractions.Prompt;

namespace MuseSpace.Infrastructure.Prompt;

/// <summary>
/// RE S4-2: 对 FileSystemPromptTemplateProvider 的缓存包装。
/// 避免每次生成都从磁盘读取模板文件。
/// </summary>
public sealed class CachedPromptTemplateProvider : IPromptTemplateProvider
{
    private readonly FileSystemPromptTemplateProvider _inner;
    private readonly IMemoryCache _cache;
    private readonly TimeSpan _expiry;

    public CachedPromptTemplateProvider(
        FileSystemPromptTemplateProvider inner,
        IMemoryCache cache,
        TimeSpan? expiry = null)
    {
        _inner = inner;
        _cache = cache;
        _expiry = expiry ?? TimeSpan.FromMinutes(5);
    }

    public async Task<PromptTemplate> GetTemplateAsync(
        string category, string name, CancellationToken cancellationToken = default)
    {
        var cacheKey = $"prompt:{category}/{name}";

        if (_cache.TryGetValue<PromptTemplate>(cacheKey, out var cached) && cached is not null)
            return cached;

        var template = await _inner.GetTemplateAsync(category, name, cancellationToken);
        _cache.Set(cacheKey, template, _expiry);
        return template;
    }
}
