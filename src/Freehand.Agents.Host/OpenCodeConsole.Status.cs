using Freehand.Agents;
using Freehand.Core;

namespace Freehand.Agents.Host;

// 只读的状态类命令：技能列表、上下文、模型列表与 /status。
public sealed partial class OpenCodeConsole
{
    /// <summary><c>/skills</c>：已索引的技能及其类别与链。</summary>
    private void ShowSkills()
    {
        var currentSkills = this.skills.Skills;
        if (currentSkills.Count == 0)
        {
            this.WriteTranscript($"{Dim}Скиллы не найдены. Положите SKILL.md в .freehand/skills/<имя>/ или ~/.freehand/skills/<имя>/, либо дайте агенту сохранить навык через save_skill.{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}Доступные индексированные скиллы ({currentSkills.Count}):{Reset}");
        foreach (var sk in currentSkills)
        {
            var desc = string.IsNullOrWhiteSpace(sk.Description) ? "(без описания)" : sk.Description;
            if (desc.Length > 100)
            {
                desc = desc[..100] + "…";
            }

            var category = !string.IsNullOrWhiteSpace(sk.Category) ? $" {Dim}[{sk.Category}]{Reset}" : string.Empty;
            var chain = sk.Chain is { Count: > 0 } ? $" {Dim}(цепочка: {string.Join(" → ", sk.Chain)}){Reset}" : string.Empty;
            this.WriteTranscript($"  {Cyan}/{sk.Name}{Reset}{category} — {desc}{chain}");
        }
    }

    /// <summary><c>/context</c>：模型、会话目录与当前 token 统计。</summary>
    private void ShowContext()
    {
        var usage = this.lastUsage ?? this.GetAgentUsage();
        this.WriteTranscript($"{Bold}Контекст и сессия:{Reset}");
        this.WriteTranscript($"  Модель:  {this.currentSelection.Name}/{this.currentSelection.Connection.Model}");
        this.WriteTranscript($"  Сессия:  {(this.session is FreehandSession fsCtx ? fsCtx.Directory : "HarnessAgent (in-memory)")}");
        if (usage is not null)
        {
            this.WriteTranscript(
                $"  Токены:  контекст {usage.ContextTokens:N0}"
                + (usage.ContextWindow is { } cw ? $" / {cw:N0}" : string.Empty)
                + $", всего in {usage.InputTokens:N0} (cache {usage.CachedTokens:N0}), out {usage.OutputTokens:N0}, ходов {usage.Turn}");
        }
        else
        {
            this.WriteTranscript("  Токены:  ходов ещё не было.");
        }
    }

    private void ShowModels()
    {
        var all = this.settings.ListAvailableModels();
        this.WriteTranscript($"{Bold}Модели из настроек ({all.Count}):{Reset}");
        if (all.Count == 0)
        {
            this.WriteTranscript($"{Dim}  В appsettings.json нет настроенных моделей.{Reset}");
        }

        foreach (var m in all)
        {
            var current = ModelQuery.IsCurrent(m, this.currentSelection);
            var ctx = m.ContextLimit is { } cw ? $" [{StatusBar.FormatTokens(cw)}]" : string.Empty;
            var creds = m.HasCredentials ? string.Empty : " [нет ключа]";
            this.WriteTranscript($"  {(current ? $"{Green}●{Reset}" : " ")} {Cyan}{m.ProviderName}{Reset} {m.ModelDisplayName} ({m.ModelId}){ctx}{creds}");
        }

        var profiles = ConnectionsStore.Overview(FreehandPaths.Home());
        if (profiles.Count > 0)
        {
            this.WriteTranscript($"{Bold}Подключения из config.json:{Reset}");
            foreach (var profile in profiles)
            {
                this.WriteTranscript($"  {(profile.Active ? $"{Green}●{Reset}" : " ")} {Cyan}{profile.Id}{Reset} ({profile.Name}) — {profile.Provider}, модель {profile.Model}");
            }
        }

        this.WriteTranscript($"{Dim}  /models <запрос> — переключиться; /connections use <id> — подключение из config.json.{Reset}");
    }

    private void ShowStatus()
    {
        var usage = this.lastUsage ?? this.GetAgentUsage();
        this.WriteTranscript($"{Bold}Статус:{Reset}");
        this.WriteTranscript($"  Модель:     {this.currentSelection.Name}/{this.currentSelection.Connection.Model} ({this.currentSelection.Provider.Name})");
        this.WriteTranscript($"  Сессия:     {(this.session is FreehandSession fs ? fs.Directory : "HarnessAgent (in-memory)")}");
        this.WriteTranscript($"  Проект:     {this.workingDirectory}");
        var login = AuthFile.HasLogin(FreehandPaths.Home());
        var savedKeys = AuthFile.FileApiKeys(FreehandPaths.Home()).Select(p => p.Key).ToList();
        var keys = ApiKeyInventory.Find(
                savedKeys.Concat(LoginCommands.Services.Values.Select(s => s.ApiKeyEnv ?? string.Empty)),
                savedKeys,
                Environment.GetEnvironmentVariable)
            .Select(k => k.Name).ToList();
        this.WriteTranscript($"  Вход:       {(login ? "ChatGPT (есть refresh-токен)" : "нет")}; ключи API: {(keys.Count > 0 ? string.Join(", ", keys) : "нет")}");
        this.WriteTranscript($"  Модель/тема: модель {this.currentSelection.Connection.Model}, тема {this.palette.Name}, полоса {this.runtime.ContextBar}");
        if (usage is not null)
        {
            this.WriteTranscript(
                $"  Токены:     контекст {usage.ContextTokens:N0}" + (usage.ContextWindow is { } cw ? $" / {cw:N0}" : string.Empty)
                + $", всего in {usage.InputTokens:N0} (cache {usage.CachedTokens:N0}), out {usage.OutputTokens:N0}, ходов {usage.Turn}");
        }
        else
        {
            this.WriteTranscript("  Токены:     ходов ещё не было.");
        }

        this.WriteTranscript($"  MCP:        {this.mcp.ConnectedCount}/{this.mcp.Statuses.Count} серверов, {this.mcp.Tools.Count} инструментов");
        this.WriteTranscript($"  Скиллы:     {this.skills.Skills.Count}");
        this.WriteTranscript($"  Настройки:  {UserConfig.FilePath(FreehandPaths.Home())}");
    }
}
