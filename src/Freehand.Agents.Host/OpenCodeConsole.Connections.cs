using System.Text.Json.Nodes;
using Freehand.Core;

namespace Freehand.Agents.Host;

// 命名连接（config.json 的 connections）：列表、激活、增改删。
public sealed partial class OpenCodeConsole
{
    private void ShowConnections(string arg)
    {
        var words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var action = words.Length > 0 ? words[0].ToLowerInvariant() : "list";
        if (action is "use" or "activate")
        {
            if (words.Length < 2)
            {
                this.WriteTranscript($"{Yellow}Укажите подключение: /connections use <id>{Reset}");
                return;
            }

            try
            {
                ConnectionsStore.ActivateProfile(FreehandPaths.Home(), words[1]);
                var next = ConnectionsStore.ResolveSelection(FreehandPaths.Home(), words[1]);
                this.ApplySelection(next);
                this.WriteTranscript($"{Green}✓ Подключение «{words[1]}» активно для новых сессий.{Reset}");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
            }

            return;
        }

        if (action == "add" || action == "set")
        {
            this.MutateConnection(action, words);
            return;
        }

        if (action == "remove")
        {
            if (words.Length < 2)
            {
                this.WriteTranscript($"{Yellow}Укажите подключение: /connections remove <id>{Reset}");
                return;
            }

            if (!this.Confirm($"Удалить подключение «{words[1]}»? Ключи в auth.json остаются."))
            {
                this.WriteTranscript($"{Dim}Оставлено.{Reset}");
                return;
            }

            try
            {
                ConnectionsStore.RemoveProfile(FreehandPaths.Home(), words[1]);
                this.WriteTranscript($"{Green}✓ Подключение удалено: {words[1]}{Reset}");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
            }

            return;
        }

        if (action != "list")
        {
            this.WriteTranscript($"{Yellow}Использование: /connections [list|use <id>|add <id> <имя> ключ=значение...|set <id> имя=<имя> ключ=значение...|remove <id>]{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}Подключения из настроек (Freehand:Providers):{Reset}");
        foreach (var (key, connection) in this.settings.Providers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var current = key.Equals(this.currentSelection.Name, StringComparison.OrdinalIgnoreCase);
            var marker = current ? $"{Green}●{Reset}" : " ";
            var display = string.IsNullOrWhiteSpace(connection.Name) ? key : connection.Name;
            var models = string.Join(", ", connection.Models.Select(m => m.Id));
            var credential = !string.IsNullOrWhiteSpace(connection.BaseUrl) ? "свой endpoint"
                : !string.IsNullOrWhiteSpace(connection.ApiKey) || !string.IsNullOrWhiteSpace(this.settings.ApiKey)
                    ? "ключ задан"
                    : "ключа нет в настройках";
            this.WriteTranscript(
                $"  {marker} {Cyan}{key}{Reset} ({display}) — {connection.Type}, {credential}, моделей: {connection.Models.Count}"
                + (current ? $" {Dim}[текущее: {this.currentSelection.Connection.Model}]{Reset}" : string.Empty));
            if (models.Length > 0)
            {
                this.WriteTranscript($"    {Dim}{models}{Reset}");
            }
        }

        var profiles = ConnectionsStore.Overview(FreehandPaths.Home());
        this.WriteTranscript($"{Bold}Подключения из config.json:{Reset}");
        if (profiles.Count == 0)
        {
            this.WriteTranscript($"{Dim}  Нет профилей: /connections add <id> <имя> provider=... api_base=... model=...{Reset}");
            return;
        }

        foreach (var profile in profiles)
        {
            var marker = profile.Active ? $"{Green}●{Reset}" : " ";
            var baseUrl = profile.ApiBase.Length > 0 ? profile.ApiBase : ConnectionsStore.DefaultApiBase(profile.Provider);
            var credential = profile.Auth == "none" || profile.Auth == "chatgpt"
                ? profile.Auth
                : profile.CredentialSource.Length > 0
                    ? $"{profile.CredentialVariable} ({profile.CredentialSource})"
                    : profile.CredentialVariable.Length > 0 ? $"{profile.CredentialVariable} (нет ключа)" : "без ключа";
            this.WriteTranscript(
                $"  {marker} {Cyan}{profile.Id}{Reset} ({profile.Name}) — {profile.Provider}, {baseUrl}, модель {profile.Model}, ключ: {credential}"
                + (profile.Active ? $" {Dim}[активно]{Reset}" : string.Empty));
        }

        this.WriteTranscript($"{Dim}  /connections use <id> — переключиться; add/set/remove — правка; ключи хранятся в auth.json (freehand-agents login --key-env NAME).{Reset}");
    }

    private void MutateConnection(string action, string[] words)
    {
        if (words.Length < 2)
        {
            this.WriteTranscript($"{Yellow}Использование: /connections {action} <id> [имя|имя=...] [provider=...] [api_base=...] [model=...] [api_key_env=...] [auth=...]{Reset}");
            return;
        }

        var id = words[1];
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var name = string.Empty;
        var makeDefault = false;
        for (var i = 2; i < words.Length; i++)
        {
            var equals = words[i].IndexOf('=');
            if (equals <= 0)
            {
                if (name.Length > 0)
                {
                    this.WriteTranscript($"{Yellow}Непонятный аргумент «{words[i]}»: нужно имя или ключ=значение.{Reset}");
                    return;
                }

                name = words[i];
                continue;
            }

            var key = words[i][..equals].Replace('-', '_').ToLowerInvariant();
            var value = words[i][(equals + 1)..];
            if (key == "default")
            {
                makeDefault = value is "true" or "1" or "yes";
            }
            else if (key == "name")
            {
                name = value;
            }
            else
            {
                fields[key] = value;
            }
        }

        try
        {
            var home = FreehandPaths.Home();
            var data = ConnectionsStore.Materialize(UserConfig.Read(home));
            var profiles = data["connections"] as JsonObject;
            JsonObject config;
            var existingProfile = profiles?[id] is JsonObject profileNode && profileNode["config"] is JsonObject storedConfig
                ? (JsonObject)storedConfig.DeepClone()
                : new JsonObject();
            if (action == "add")
            {
                if (existingProfile.Count > 0)
                {
                    this.WriteTranscript($"{Yellow}Подключение «{id}» уже есть: /connections set {id} ...{Reset}");
                    return;
                }

                if (name.Length == 0)
                {
                    this.WriteTranscript($"{Yellow}Укажите имя: /connections add {id} <имя> provider=... model=...{Reset}");
                    return;
                }

                config = new JsonObject { ["provider"] = "openai-responses" };
            }
            else
            {
                if (existingProfile.Count == 0)
                {
                    this.WriteTranscript($"{Yellow}Подключение «{id}» не найдено.{Reset}");
                    return;
                }

                config = existingProfile;
                if (name.Length == 0)
                {
                    name = WebValue.String(profiles?[id], "name");
                }
            }

            foreach (var (key, value) in fields)
            {
                if (key is not ("provider" or "api_base" or "model" or "api_key_env" or "auth" or "reasoning_effort"))
                {
                    this.WriteTranscript($"{Yellow}Неизвестное поле подключения «{key}». Допустимы: provider, api_base, model, api_key_env, auth, reasoning_effort.{Reset}");
                    return;
                }

                config[key] = value;
            }

            var savedId = ConnectionsStore.SaveProfile(home, action == "add" ? null : id, name, config, makeDefault);
            this.WriteTranscript($"{Green}✓ Подключение сохранено: {savedId} ({name}){Reset}"
                + (makeDefault ? $" {Dim}[активно для новых сессий]{Reset}" : $"{Dim}; /connections use {savedId} — переключиться{Reset}"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or SettingsFileException)
        {
            this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
        }
    }
}
