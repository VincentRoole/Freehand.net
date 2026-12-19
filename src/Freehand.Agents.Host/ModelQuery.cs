namespace Freehand.Agents.Host;

/// <summary>按文本在设置的模型列表中查找：模型选择器的过滤与 <c>/model</c>、<c>/models</c> 的解析。</summary>
public static class ModelQuery
{
    /// <summary>
    /// 模型选择器（Ctrl+P / Ctrl+M）的过滤：提供商名称、模型 id 或显示名包含查询（不区分大小写）；
    /// 空白查询返回全部。
    /// </summary>
    /// <param name="models">设置中的全部模型。</param>
    /// <param name="query">过滤文本。</param>
    public static List<ModelChoice> Filter(IReadOnlyList<ModelChoice> models, string query) =>
        [.. models.Where(m =>
            string.IsNullOrWhiteSpace(query)
            || m.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || m.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || m.ModelDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))];

    /// <summary>
    /// 按查询解析一个模型：先按 <c>提供商/模型</c>（模型 id 等于或包含查询），
    /// 然后取提供商名称、模型 id 或显示名等于或包含查询的第一个模型。
    /// </summary>
    /// <param name="models">设置中的全部模型。</param>
    /// <param name="query">查询。</param>
    public static ModelChoice? Resolve(IReadOnlyList<ModelChoice> models, string query)
    {
        var slash = query.IndexOf('/');
        ModelChoice? match = null;
        if (slash > 0)
        {
            var providerName = query[..slash];
            var modelName = query[(slash + 1)..];
            match = models.FirstOrDefault(m =>
                m.ProviderName.Equals(providerName, StringComparison.OrdinalIgnoreCase)
                && (m.ModelId.Equals(modelName, StringComparison.OrdinalIgnoreCase)
                    || m.ModelId.Contains(modelName, StringComparison.OrdinalIgnoreCase)));
        }

        return match ?? models.FirstOrDefault(m =>
            m.ModelId.Equals(query, StringComparison.OrdinalIgnoreCase)
            || m.ProviderName.Equals(query, StringComparison.OrdinalIgnoreCase)
            || m.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || m.ModelDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>该模型是否就是当前选择（提供商名称与模型 id 都相同）。</summary>
    /// <param name="model">候选模型。</param>
    /// <param name="current">当前选择。</param>
    public static bool IsCurrent(ModelChoice model, ModelSelection current) =>
        model.ProviderName.Equals(current.Name, StringComparison.OrdinalIgnoreCase)
        && model.ModelId == current.Connection.Model;
}
