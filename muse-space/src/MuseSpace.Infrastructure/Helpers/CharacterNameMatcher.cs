using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Helpers;

/// <summary>
/// RE S4-5: 模糊角色名匹配。
/// 匹配策略：精确 → 忽略大小写 → 去姓氏（取最后一个名字段） → 包含匹配。
/// </summary>
public static class CharacterNameMatcher
{
    /// <summary>
    /// 根据 LLM 返回的名字查找最佳匹配的角色，返回其 Id。
    /// </summary>
    public static Guid? FindBestMatch(string? name, IReadOnlyList<Character> characters)
    {
        if (string.IsNullOrWhiteSpace(name) || characters.Count == 0)
            return null;

        var trimmed = name.Trim();

        // 1. 精确匹配
        var exact = characters.FirstOrDefault(c =>
            string.Equals(c.Name, trimmed, StringComparison.Ordinal));
        if (exact is not null) return exact.Id;

        // 2. 忽略大小写
        var ignoreCase = characters.FirstOrDefault(c =>
            string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (ignoreCase is not null) return ignoreCase.Id;

        // 3. 去姓氏（中文名：去掉第一个字；西文名：取 first name 即最后一个空格后的部分）
        var givenName = ExtractGivenName(trimmed);
        if (givenName is not null)
        {
            var byGiven = characters.FirstOrDefault(c =>
            {
                var cGiven = ExtractGivenName(c.Name);
                return cGiven is not null &&
                       string.Equals(cGiven, givenName, StringComparison.OrdinalIgnoreCase);
            });
            if (byGiven is not null) return byGiven.Id;
        }

        // 4. 包含匹配（只要角色库中某个名字包含输入，或输入包含角色名）
        // 优先选最短的匹配避免歧义
        var contains = characters
            .Where(c => c.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                        || trimmed.Contains(c.Name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => Math.Abs(c.Name.Length - trimmed.Length))
            .FirstOrDefault();
        if (contains is not null) return contains.Id;

        return null;
    }

    /// <summary>
    /// 批量匹配名字列表，返回匹配到的 Id 列表。
    /// </summary>
    public static List<Guid>? ResolveIds(List<string>? names, IReadOnlyList<Character> characters)
    {
        if (names is null || names.Count == 0) return null;
        var ids = names
            .Select(n => FindBestMatch(n, characters))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        return ids.Count == 0 ? null : ids;
    }

    private static string? ExtractGivenName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        // 中文名（无空格，长度 ≥ 2）：去掉第一个字
        if (!name.Contains(' ') && name.Length >= 2 && IsCjk(name[0]))
            return name[1..];

        // 西文名（有空格）：取最后一个空格前的部分（first name 通常在前）
        var spaceIdx = name.IndexOf(' ');
        if (spaceIdx > 0 && spaceIdx < name.Length - 1)
            return name[..spaceIdx];

        return null;
    }

    private static bool IsCjk(char c)
        => c >= '\u4E00' && c <= '\u9FFF';
}
