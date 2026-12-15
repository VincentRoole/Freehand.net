using System.Text.Json;

namespace Freehand.Voice.Models;

/// <summary>Определяет корневой каталог моделей (общий с MyASR: <c>%LOCALAPPDATA%\MyASR\models</c>).</summary>
public static class ModelRoot
{
    public const string EnvVarName = "MYASR_MODELS_DIR";

    /// <summary>Возвращает каталог данных MyASR в профиле пользователя.</summary>
    public static string DefaultMyAsrDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyASR");

    /// <summary>
    /// Выбирает корневой каталог моделей по приоритету:
    /// явный путь из настроек → переменная <c>MYASR_MODELS_DIR</c> → <c>%LOCALAPPDATA%\MyASR\models</c>.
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

/// <summary>Пути к файлам одной модели внутри корневого каталога моделей.</summary>
public sealed class ModelPaths
{
    public ModelPaths(string modelsRoot, ModelDescriptor model)
    {
        this.Model = model;
        this.Root = Path.Combine(modelsRoot, model.FolderName);
    }

    public ModelDescriptor Model { get; }

    /// <summary>Полный путь к папке конкретной модели.</summary>
    public string Root { get; }

    /// <summary>Полный путь к файлу модели по его локальному имени.</summary>
    public string File(string localName) => Path.Combine(this.Root, localName);

    /// <summary>Проверяет, что все файлы модели уже присутствуют на диске.</summary>
    public bool IsComplete() => this.Model.Files.All(f => System.IO.File.Exists(this.File(f.LocalName)));
}

/// <summary>Настройки, прочитанные из <c>%LOCALAPPDATA%\MyASR\settings.json</c> (если установлен MyASR).</summary>
public sealed record MyAsrUserConfig(
    string? ModelId,
    string? MicDeviceId,
    bool? TermsEnabled,
    IReadOnlyDictionary<string, string>? ModelSources)
{
    public static readonly MyAsrUserConfig Empty = new(null, null, null, null);

    /// <summary>Читает настройки MyASR с диска; при отсутствии или повреждении файла возвращает пустую конфигурацию.</summary>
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

    /// <summary>Выбирает модель: явная настройка → модель из MyASR (если скачана) → первая скачанная → модель по умолчанию.</summary>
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
