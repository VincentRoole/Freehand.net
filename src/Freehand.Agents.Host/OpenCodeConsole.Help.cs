namespace Freehand.Agents.Host;

// /help 的文本：命令与快捷键一览。放在单独的文件里，免得它夹在命令处理代码中间。
public sealed partial class OpenCodeConsole
{
    /// <summary><c>/help</c>：命令与快捷键。</summary>
    private void WriteHelp()
    {
        this.WriteTranscript($"{Bold}命令与快捷键：{Reset}");
        this.WriteTranscript($"  {Cyan}Alt+D{Reset}                       — 语音输入（开始/停止听写；Enter 发送，Esc 取消）");
        this.WriteTranscript($"  {Cyan}/voice [命令]{Reset}               — 语音输入状态，选择麦克风与 ASR 模型");
        this.WriteTranscript($"  {Cyan}Ctrl+P / Ctrl+M{Reset}             — 交互式切换 AI 模型");
        this.WriteTranscript($"  {Cyan}/model [名称]{Reset}               — 从列表中选择模型，或按名称切换");
        this.WriteTranscript($"  {Cyan}/thinking [强度]{Reset}            — 模型推理：on/off/low/medium/high/show/hide");
        this.WriteTranscript($"  {Cyan}/mcp [reload]{Reset}               — MCP 服务器状态及其工具列表");
        this.WriteTranscript($"  {Cyan}/skills{Reset}                     — 可用技能列表");
        this.WriteTranscript($"  {Cyan}/skill <名称> ...{Reset}           — 激活技能执行任务（或 /<名称>）");
        this.WriteTranscript($"  {Cyan}/context{Reset}                    — 上下文、会话与 Token 信息");
        this.WriteTranscript($"  {Cyan}/details [名称|full [名称]|commands [名称]|all|history [起] [止]|db]{Reset} — 会话详情与 SQLite 中的历史（JSON）");
        this.WriteTranscript($"  {Cyan}/undo{Reset}                       — 把文件恢复到上一条消息之前的状态");
        this.WriteTranscript($"  {Cyan}/rewind [编号]{Reset}              — 把文件恢复到选定回合之前的状态（不带编号的 /rewind 列出快照）");
        this.WriteTranscript($"  {Cyan}/export [文件]{Reset}              — 把会话导出为 HTML（或 Markdown：/export notes.md）");
        this.WriteTranscript($"  {Cyan}/stats [天数]{Reset}               — 一段时间内的 Token 用量；--by-model 按模型分组");
        this.WriteTranscript($"  {Cyan}/git{Reset}                        — 仓库状态与下一步建议");
        this.WriteTranscript($"  {Cyan}/commit <信息>{Reset}              — 提交全部更改");
        this.WriteTranscript($"  {Cyan}/push{Reset}                       — 推送分支（确认前会显示目标）");
        this.WriteTranscript($"  {Cyan}/pull{Reset}                       — 仅以快进方式更新分支（git pull --ff-only）");
        this.WriteTranscript($"  {Cyan}/branch <名称> [基准]{Reset}       — 创建分支并切换过去");
        this.WriteTranscript($"  {Cyan}/worktree <分支> [基准]{Reset}     — 为新对话创建单独的工作树");
        this.WriteTranscript($"  {Cyan}/merge-back{Reset}                 — 把工作树的分支合并到仓库的主分支");
        this.WriteTranscript($"  {Cyan}/connections [use|add|set|remove]{Reset} — 命名连接：列表、启用、修改");
        this.WriteTranscript($"  {Cyan}/theme [dark|light|auto]{Reset}    — 终端主题（深色、浅色、跟随背景）");
        this.WriteTranscript($"  {Cyan}/models [查询]{Reset}              — 设置中的模型；带查询时直接切换");
        this.WriteTranscript($"  {Cyan}/status, /usage{Reset}             — 模型、凭据、上下文、Token、MCP 与技能");
        this.WriteTranscript($"  {Cyan}/doctor{Reset}                     — 离线自检环境与安全设置");
        this.WriteTranscript($"  {Cyan}/gc [天数] [--dry-run]{Reset}      — 清理 ~/.freehand（回收站、trace、outputs）");
        this.WriteTranscript($"  {Cyan}/limits{Reset}                     — 套餐限额余量（需要 Freehand.Auth）");
        this.WriteTranscript($"  {Cyan}/suggest{Reset}                    — 预测下一条消息（按需）");
        this.WriteTranscript($"  {Dim}自己的命令{Reset}                  — /init、/review 与 ~/.freehand/commands/*.md；@文件 补全路径，!命令 执行自己的 shell 命令");
        this.WriteTranscript($"  {Cyan}/clear{Reset}                      — 开始新的空会话");
        this.WriteTranscript($"  {Cyan}/exit{Reset}                       — 退出程序");
        this.WriteTranscript($"  {Dim}Alt+Enter 换行，Tab 补全命令，Ctrl+V 粘贴剪贴板图片，回合进行中按 Enter 在下一步引导，空输入时按 ↑ 取回排队消息，Esc/Ctrl+C 中断任务{Reset}");
    }
}
