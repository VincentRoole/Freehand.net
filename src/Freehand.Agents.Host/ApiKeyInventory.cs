namespace Freehand.Agents.Host;

/// <summary>一个可见的 API 密钥：变量名与来源（<c>environment</c> 或 <c>saved</c>）。</summary>
public sealed record ApiKeySource(string Name, string Where);

/// <summary>哪些 API 密钥当前可用——TUI 的 <c>/status</c> 与命令行的 <c>status</c> 共用。</summary>
public static class ApiKeyInventory
{
    /// <summary>
    /// 对每个候选名称：环境变量里有就是 <c>environment</c>，否则保存在 auth.json 里就是 <c>saved</c>；
    /// 两者都没有的不列出。结果按名称排序。
    /// </summary>
    /// <param name="candidates">候选变量名（服务的变量与已保存的密钥名）。</param>
    /// <param name="savedNames">保存在 auth.json 中的密钥的变量名。</param>
    /// <param name="environment">读取环境变量。</param>
    public static List<ApiKeySource> Find(IEnumerable<string> candidates, IEnumerable<string> savedNames, Func<string, string?> environment)
    {
        var saved = savedNames.ToHashSet(StringComparer.Ordinal);
        return [.. candidates.Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(name => new ApiKeySource(
                name,
                !string.IsNullOrEmpty(environment(name)) ? "environment" : saved.Contains(name) ? "saved" : string.Empty))
            .Where(source => source.Where.Length > 0)];
    }
}
