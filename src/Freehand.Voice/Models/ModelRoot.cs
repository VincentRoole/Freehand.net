using System.Text.Json;

namespace Freehand.Voice.Models;

/// <summary>确定模型根目录（与 MyASR 共享：<c>%LOCALAPPDATA%\MyASR\models</c>）。</summary>
public static class ModelRoot
{
    public const string EnvVarName = "MYASR_MODELS_DIR";

    /// <summary>返回用户配置文件中 MyASR 的数据目录。</summary>
    public static string DefaultMyAsrDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyASR");

    /// <summary>
    /// 按优先级选择模型根目录：
    /// 设置中的显式路径 → 环境变量 <c>MYASR_MODELS_DIR</c> → <c>%LOCALAPPDATA%\MyASR\models</c>。
    /// </summary>
    public static string Resolve(string? explicitDirectory = null, Func<string, string?>? environment = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(explicitDirectory.Trim());
        }

        var env = (environment ?? Environment.GetEnvironmentVariable)(EnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env.Trim());
        }

        return Path.Combine(DefaultMyAsrDataDirectory(), "models");
    }
}

/// <summary>模型根目录内单个模型各文件的路径。</summary>
public sealed class ModelPaths
{
    public ModelPaths(string modelsRoot, ModelDescriptor model)
    {
        this.Model = model;
        this.Root = Path.Combine(modelsRoot, model.FolderName);
    }

    public ModelDescriptor Model { get; }

    /// <summary>特定模型文件夹的完整路径。</summary>
    public string Root { get; }

    /// <summary>根据本地文件名返回模型文件的完整路径。</summary>
    public string File(string localName) => Path.Combine(this.Root, localName);

    /// <summary>检查模型的全部文件是否已存在于磁盘上。</summary>
    public bool IsComplete() => this.Model.Files.All(f => System.IO.File.Exists(this.File(f.LocalName)));
}

/// <summary>从 <c>%LOCALAPPDATA%\MyASR\settings.json</c> 读取的设置（如果安装了 MyASR）。</summary>
public sealed record MyAsrUserConfig(
    string? ModelId,
    string? MicDeviceId,
    bool? TermsEnabled,
    IReadOnlyDictionary<string, string>? ModelSources)
{
    public static readonly MyAsrUserConfig Empty = new(null, null, null, null);

    /// <summary>从磁盘读取 MyASR 设置；文件缺失或损坏时返回空配置。</summary>
    public static MyAsrUserConfig Load(string? settingsPath = null)
    {
        var path = settingsPath ?? Path.Combine(ModelRoot.DefaultMyAsrDataDirectory(), "settings.json");
        if (!File.Exists(path))
        {
            return Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            string? modelId = root.TryGetProperty("ModelId", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            string? micId = root.TryGetProperty("MicDeviceId", out var mic) && mic.ValueKind == JsonValueKind.String ? mic.GetString() : null;
            bool? terms = root.TryGetProperty("TermsEnabled", out var t) && t.ValueKind is JsonValueKind.True or JsonValueKind.False ? t.GetBoolean() : null;
            Dictionary<string, string>? sources = null;
            if (root.TryGetProperty("ModelSources", out var src) && src.ValueKind == JsonValueKind.Object)
            {
                sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in src.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        sources[prop.Name] = prop.Value.GetString()!;
                    }
                }
            }

            return new MyAsrUserConfig(modelId, micId, terms, sources);
        }
        catch
        {
            return Empty;
        }
    }

    /// <summary>选择模型：显式设置 → MyASR 的模型（如果已下载）→ 第一个已下载的 → 默认模型。</summary>
    public static ModelDescriptor SelectModel(string modelsRoot, string? explicitModelId, MyAsrUserConfig? myAsrConfig)
    {
        if (ModelCatalog.TryFind(explicitModelId) is { } explicitModel)
        {
            return explicitModel;
        }

        if (ModelCatalog.TryFind(myAsrConfig?.ModelId) is { } fromMyAsr
            && new ModelPaths(modelsRoot, fromMyAsr).IsComplete())
        {
            return fromMyAsr;
        }

        foreach (var candidate in ModelCatalog.All)
        {
            if (new ModelPaths(modelsRoot, candidate).IsComplete())
            {
                return candidate;
            }
        }

        return ModelCatalog.TryFind(myAsrConfig?.ModelId) ?? ModelCatalog.Default;
    }
}
