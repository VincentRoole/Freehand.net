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
            this.WriteTranscript($"{Dim}未找到技能。请把 SKILL.md 放到 .freehand/skills/<名称>/ 或 ~/.freehand/skills/<名称>/，或让智能体通过 save_skill 保存技能。{Reset}");
            return;
        }

        this.WriteTranscript($"{Bold}可用的已索引技能（{currentSkills.Count}）：{Reset}");
        foreach (var sk in currentSkills)
        {
            var desc = string.IsNullOrWhiteSpace(sk.Description) ? "（无描述）" : sk.Description;
            if (desc.Length > 100)
            {
                desc = desc[..100] + "…";
            }

            var category = !string.IsNullOrWhiteSpace(sk.Category) ? $" {Dim}[{sk.Category}]{Reset}" : string.Empty;
            var chain = sk.Chain is { Count: > 0 } ? $" {Dim}（链：{string.Join(" → ", sk.Chain)}）{Reset}" : string.Empty;
            this.WriteTranscript($"  {Cyan}/{sk.Name}{Reset}{category} — {desc}{chain}");
        }
    }

    /// <summary><c>/context</c>：模型、会话目录与当前 token 统计。</summary>
    private void ShowContext()
    {
        var usage = this.lastUsage ?? this.GetAgentUsage();
        this.WriteTranscript($"{Bold}上下文与会话：{Reset}");
        this.WriteTranscript($"  模型:    {this.currentSelection.Name}/{this.currentSelection.Connection.Model}");
        this.WriteTranscript($"  会话:    {(this.session is FreehandSession fsCtx ? fsCtx.Directory : "HarnessAgent（内存中）")}");
        if (usage is not null)
        {
            this.WriteTranscript(
                $"  Token:   上下文 {usage.ContextTokens:N0}"
                + (usage.ContextWindow is { } cw ? $" / {cw:N0}" : string.Empty)
                + $"，累计输入 {usage.InputTokens:N0}（缓存 {usage.CachedTokens:N0}），输出 {usage.OutputTokens:N0}，回合 {usage.Turn}");
        }
        else
        {
            this.WriteTranscript("  Token:   还没有回合。");
        }
    }

    private void ShowModels()
    {
        var all = this.settings.ListAvailableModels();
        this.WriteTranscript($"{Bold}设置中的模型（{all.Count}）：{Reset}");
        if (all.Count == 0)
        {
            this.WriteTranscript($"{Dim}  appsettings.json 中没有配置任何模型。{Reset}");
        }

        foreach (var m in all)
        {
            var current = ModelQuery.IsCurrent(m, this.currentSelection);
            var ctx = m.ContextLimit is { } cw ? $" [{StatusBar.FormatTokens(cw)}]" : string.Empty;
            var creds = m.HasCredentials ? string.Empty : " [没有密钥]";
            this.WriteTranscript($"  {(current ? $"{Green}●{Reset}" : " ")} {Cyan}{m.ProviderName}{Reset} {m.ModelDisplayName} ({m.ModelId}){ctx}{creds}");
        }

        var profiles = ConnectionsStore.Overview(FreehandPaths.Home());
        if (profiles.Count > 0)
        {
            this.WriteTranscript($"{Bold}config.json 中的连接：{Reset}");
            foreach (var profile in profiles)
            {
                this.WriteTranscript($"  {(profile.Active ? $"{Green}●{Reset}" : " ")} {Cyan}{profile.Id}{Reset} ({profile.Name})—— {profile.Provider}，模型 {profile.Model}");
            }
        }

        this.WriteTranscript($"{Dim}  /models <查询> 切换模型；/connections use <id> 使用 config.json 中的连接。{Reset}");
    }

    private void ShowStatus()
    {
        var usage = this.lastUsage ?? this.GetAgentUsage();
        this.WriteTranscript($"{Bold}状态：{Reset}");
        this.WriteTranscript($"  模型:       {this.currentSelection.Name}/{this.currentSelection.Connection.Model}（{this.currentSelection.Provider.Name}）");
        this.WriteTranscript($"  会话:       {(this.session is FreehandSession fs ? fs.Directory : "HarnessAgent（内存中）")}");
        this.WriteTranscript($"  项目:       {this.workingDirectory}");
        var login = AuthFile.HasLogin(FreehandPaths.Home());
        var savedKeys = AuthFile.FileApiKeys(FreehandPaths.Home()).Select(p => p.Key).ToList();
        var keys = ApiKeyInventory.Find(
                savedKeys.Concat(LoginCommands.Services.Values.Select(s => s.ApiKeyEnv ?? string.Empty)),
                savedKeys,
                Environment.GetEnvironmentVariable)
            .Select(k => k.Name).ToList();
        this.WriteTranscript($"  登录:       {(login ? "ChatGPT（有 refresh 令牌）" : "无")}；API 密钥：{(keys.Count > 0 ? string.Join(", ", keys) : "无")}");
        this.WriteTranscript($"  模型/主题: 模型 {this.currentSelection.Connection.Model}，主题 {this.palette.Name}，上下文条 {this.runtime.ContextBar}");
        if (usage is not null)
        {
            this.WriteTranscript(
                $"  Token:      上下文 {usage.ContextTokens:N0}" + (usage.ContextWindow is { } cw ? $" / {cw:N0}" : string.Empty)
                + $"，累计输入 {usage.InputTokens:N0}（缓存 {usage.CachedTokens:N0}），输出 {usage.OutputTokens:N0}，回合 {usage.Turn}");
        }
        else
        {
            this.WriteTranscript("  Token:      还没有回合。");
        }

        this.WriteTranscript($"  MCP:        {this.mcp.ConnectedCount}/{this.mcp.Statuses.Count} 个服务器，{this.mcp.Tools.Count} 个工具");
        this.WriteTranscript($"  技能:       {this.skills.Skills.Count}");
        this.WriteTranscript($"  设置:       {UserConfig.FilePath(FreehandPaths.Home())}");
    }
}
