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
                this.WriteTranscript($"{Yellow}请指定连接：/connections use <id>{Reset}");
                return;
            }

            try
            {
                ConnectionsStore.ActivateProfile(FreehandPaths.Home(), words[1]);
                var next = ConnectionsStore.ResolveSelection(FreehandPaths.Home(), words[1]);
                this.ApplySelection(next);
                this.WriteTranscript($"{Green}✓ 连接「{words[1]}」已设为新会话使用的连接。{Reset}");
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
                this.WriteTranscript($"{Yellow}请指定连接：/connections remove <id>{Reset}");
                return;
            }

            if (!this.Confirm($"删除连接「{words[1]}」？auth.json 中的密钥会保留。"))
            {
                this.WriteTranscript($"{Dim}已保留，未更改。{Reset}");
                return;
            }

            try
            {
                ConnectionsStore.RemoveProfile(FreehandPaths.Home(), words[1]);
                this.WriteTranscript($"{Green}✓ 连接已删除：{words[1]}{Reset}");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
            }

            return;
        }

        if (action != "list")
        {
            this.WriteTranscript($"{Yellow}用法：/connections [list|use <id>|add <id> <名称> 键=值...|set <id> name=<名称> 键=值...|remove <id>]{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}设置中的连接（Freehand:Providers）：{Reset}");
        foreach (var (key, connection) in this.settings.Providers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var current = key.Equals(this.currentSelection.Name, StringComparison.OrdinalIgnoreCase);
            var marker = current ? $"{Green}●{Reset}" : " ";
            var display = string.IsNullOrWhiteSpace(connection.Name) ? key : connection.Name;
            var models = string.Join(", ", connection.Models.Select(m => m.Id));
            var credential = !string.IsNullOrWhiteSpace(connection.BaseUrl) ? "自定义端点"
                : !string.IsNullOrWhiteSpace(connection.ApiKey) || !string.IsNullOrWhiteSpace(this.settings.ApiKey)
                    ? "已设置密钥"
                    : "设置中没有密钥";
            this.WriteTranscript(
                $"  {marker} {Cyan}{key}{Reset}（{display}）—— {connection.Type}，{credential}，模型数：{connection.Models.Count}"
                + (current ? $" {Dim}[当前：{this.currentSelection.Connection.Model}]{Reset}" : string.Empty));
            if (models.Length > 0)
            {
                this.WriteTranscript($"    {Dim}{models}{Reset}");
            }
        }

        var profiles = ConnectionsStore.Overview(FreehandPaths.Home());
        this.WriteTranscript($"{Bold}config.json 中的连接：{Reset}");
        if (profiles.Count == 0)
        {
            this.WriteTranscript($"{Dim}  没有连接配置：/connections add <id> <名称> provider=... api_base=... model=...{Reset}");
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
                    : profile.CredentialVariable.Length > 0 ? $"{profile.CredentialVariable}（没有密钥）" : "无密钥";
            this.WriteTranscript(
                $"  {marker} {Cyan}{profile.Id}{Reset}（{profile.Name}）—— {profile.Provider}，{baseUrl}，模型 {profile.Model}，密钥：{credential}"
                + (profile.Active ? $" {Dim}[使用中]{Reset}" : string.Empty));
        }

        this.WriteTranscript($"{Dim}  /connections use <id> 切换；add/set/remove 修改；密钥保存在 auth.json 中（freehand-agents login --key-env NAME）。{Reset}");
    }

    private void MutateConnection(string action, string[] words)
    {
        if (words.Length < 2)
        {
            this.WriteTranscript($"{Yellow}用法：/connections {action} <id> [名称|name=...] [provider=...] [api_base=...] [model=...] [api_key_env=...] [auth=...]{Reset}");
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
                    this.WriteTranscript($"{Yellow}无法理解的参数「{words[i]}」：需要名称或 键=值。{Reset}");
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
                    this.WriteTranscript($"{Yellow}连接「{id}」已存在：/connections set {id} ...{Reset}");
                    return;
                }

                if (name.Length == 0)
                {
                    this.WriteTranscript($"{Yellow}请指定名称：/connections add {id} <名称> provider=... model=...{Reset}");
                    return;
                }

                config = new JsonObject { ["provider"] = "openai-responses" };
            }
            else
            {
                if (existingProfile.Count == 0)
                {
                    this.WriteTranscript($"{Yellow}未找到连接「{id}」。{Reset}");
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
                    this.WriteTranscript($"{Yellow}未知的连接字段「{key}」。可用：provider、api_base、model、api_key_env、auth、reasoning_effort。{Reset}");
                    return;
                }

                config[key] = value;
            }

            var savedId = ConnectionsStore.SaveProfile(home, action == "add" ? null : id, name, config, makeDefault);
            this.WriteTranscript($"{Green}✓ 连接已保存：{savedId}（{name}）{Reset}"
                + (makeDefault ? $" {Dim}[新会话使用]{Reset}" : $"{Dim}；/connections use {savedId} 切换到它{Reset}"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or SettingsFileException)
        {
            this.WriteTranscript($"{Yellow}{ex.Message}{Reset}");
        }
    }
}
