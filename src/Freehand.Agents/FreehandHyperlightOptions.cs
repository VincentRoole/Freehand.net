#pragma warning disable MAAI001

using HyperlightSandbox.Guest.Python;
using Microsoft.Agents.AI.Hyperlight;
using Microsoft.Extensions.AI;

namespace Freehand.Agents;

/// <summary>Hyperlight 微虚拟机的访客后端，用于 <c>execute_code</c> 工具。</summary>
public enum HyperlightBackendKind
{
    /// <summary>内置 JavaScript 解释器（无需外部访客模块）。</summary>
    JavaScript,

    /// <summary>来自包 <c>Hyperlight.HyperlightSandbox.Guest.Python</c> 的预编译 AOT Python 模块。</summary>
    Python,

    /// <summary>任意访客模块 <c>.wasm</c> 或 <c>.aot</c>，由 <see cref="FreehandHyperlightOptions.ModulePath"/> 指定。</summary>
    Wasm,
}

/// <summary>微虚拟机 <see cref="HyperlightCodeActProvider"/> 中隔离执行代码的设置。</summary>
public sealed class FreehandHyperlightOptions
{
    /// <summary>是否启用 Hyperlight 微虚拟机沙箱。</summary>
    public bool Enabled { get; init; }

    /// <summary>客户机（Guest）后端（<see cref="HyperlightBackendKind.Python"/>、<see cref="HyperlightBackendKind.JavaScript"/> 或 <see cref="HyperlightBackendKind.Wasm"/>）。</summary>
    public HyperlightBackendKind Backend { get; init; } = HyperlightBackendKind.Python;

    /// <summary><c>.wasm</c>/<c>.aot</c> 模块的路径（对于 <see cref="HyperlightBackendKind.Wasm"/> 为必填）。</summary>
    public string? ModulePath { get; init; }

    /// <summary>客户机堆大小（例如 <c>"128Mi"</c>）；<see langword="null"/> 表示使用后端默认值。</summary>
    public string? HeapSize { get; init; }

    /// <summary>客户机栈大小（例如 <c>"35Mi"</c>）；<see langword="null"/> 表示使用后端默认值。</summary>
    public string? StackSize { get; init; }

    /// <summary>单次 <c>execute_code</c> 调用的超时时间。</summary>
    public TimeSpan? ExecutionTimeout { get; init; }

    /// <summary>是否向模型返回沙箱内部详细的执行错误消息。</summary>
    public bool IncludeDetailedErrors { get; init; } = true;

    /// <summary>是否将代理的工作目录挂载为沙箱内的 <c>/input</c>。</summary>
    public bool MountWorkingDirectory { get; init; } = true;

    /// <summary>将主机上的文件和目录额外挂载到沙箱内部。</summary>
    public IReadOnlyList<FileMount>? FileMounts { get; init; }

    /// <summary>沙箱内可用的出站 HTTP 域名和方法的白名单。</summary>
    public IReadOnlyList<AllowedDomain>? AllowedDomains { get; init; }

    /// <summary>通过 <c>call_tool(...)</c> 传入沙箱内部的工具。</summary>
    public IReadOnlyList<AIFunction>? SandboxTools { get; init; }

    /// <summary><c>execute_code</c> 调用的确认模式。</summary>
    public CodeActApprovalMode ApprovalMode { get; init; } = CodeActApprovalMode.NeverRequire;

    /// <summary>为给定的工作目录构建 <see cref="HyperlightCodeActProviderOptions"/>。</summary>
    public HyperlightCodeActProviderOptions ToProviderOptions(string workingDirectory)
    {
        HyperlightCodeActProviderOptions providerOptions;
        switch (this.Backend)
        {
            case HyperlightBackendKind.JavaScript:
                providerOptions = HyperlightCodeActProviderOptions.CreateForJavaScript();
                break;
            case HyperlightBackendKind.Python:
                providerOptions = HyperlightCodeActProviderOptions.CreateForWasm(PythonGuestModule.GetModulePath());
                break;
            case HyperlightBackendKind.Wasm:
                if (string.IsNullOrWhiteSpace(this.ModulePath))
                {
                    throw new ArgumentException(
                        "Для Hyperlight-бэкенда Wasm необходимо указать путь к модулю (ModulePath).",
                        nameof(this.ModulePath));
                }

                providerOptions = HyperlightCodeActProviderOptions.CreateForWasm(Path.GetFullPath(this.ModulePath));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(this.Backend), this.Backend, "Неизвестный бэкенд Hyperlight.");
        }

        providerOptions.HeapSize = this.HeapSize;
        providerOptions.StackSize = this.StackSize;
        if (this.ExecutionTimeout is { } timeout)
        {
            providerOptions.ExecutionTimeout = timeout;
        }

        providerOptions.IncludeDetailedErrors = this.IncludeDetailedErrors;
        providerOptions.ApprovalMode = this.ApprovalMode;

        if (this.MountWorkingDirectory && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            providerOptions.HostInputDirectory = Path.GetFullPath(workingDirectory);
        }

        if (this.FileMounts is { Count: > 0 })
        {
            providerOptions.FileMounts = [.. this.FileMounts];
        }

        if (this.AllowedDomains is { Count: > 0 })
        {
            providerOptions.AllowedDomains = [.. this.AllowedDomains];
        }

        if (this.SandboxTools is { Count: > 0 })
        {
            providerOptions.Tools = [.. this.SandboxTools];
        }

        return providerOptions;
    }
}
