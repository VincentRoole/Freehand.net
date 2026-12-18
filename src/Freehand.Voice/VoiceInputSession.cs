using Freehand.Voice.Asr;
using Freehand.Voice.Audio;
using Freehand.Voice.Models;
using Freehand.Voice.Terms;

namespace Freehand.Voice;

/// <summary>语音输入的初始化参数。</summary>
public sealed record VoiceInputOptions(
    string? ModelsDirectory = null,
    string? ModelId = null,
    string? MicDeviceId = null,
    bool TermsEnabled = true);

/// <summary>面向 Freehand 控制台界面的高层语音输入会话。</summary>
public sealed class VoiceInputSession : IDisposable
{
    private readonly HttpClient httpClient;
    private readonly IMicCapture mic;
    private readonly ModelProvider modelProvider;
    private readonly AsrService asr;
    private readonly TermDictionary? terms;

    private DeviceInfo? currentMic;
    private bool disposed;

    public VoiceInputSession(VoiceInputOptions options, IMicCapture? micOverride = null)
    {
        var myAsrConfig = MyAsrUserConfig.Load();
        this.ModelsRoot = ModelRoot.Resolve(options.ModelsDirectory);
        var selectedModel = MyAsrUserConfig.SelectModel(this.ModelsRoot, options.ModelId, myAsrConfig);

        this.httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        this.modelProvider = new ModelProvider(this.httpClient, myAsrConfig.ModelSources);

        if (micOverride is not null)
        {
            this.mic = micOverride;
        }
        else if (OperatingSystem.IsWindows())
        {
            this.mic = new WasapiMicCapture();
        }
        else
        {
            throw new PlatformNotSupportedException("Локальный голосовой ввод WASAPI поддерживается только на Windows.");
        }

        var useTerms = options.TermsEnabled && (myAsrConfig.TermsEnabled ?? true);
        this.terms = useTerms ? TermDictionary.LoadDefault() : null;

        this.asr = new AsrService(
            this.mic,
            descriptor => GigaAmRnnTEngine.Create(new ModelPaths(this.ModelsRoot, descriptor)),
            selectedModel,
            this.terms is not null ? this.terms.Apply : null);

        this.asr.PreviewReady += text => this.PreviewChanged?.Invoke(text);

        var preferredMic = !string.IsNullOrWhiteSpace(options.MicDeviceId)
            ? options.MicDeviceId
            : myAsrConfig.MicDeviceId;
        this.currentMic = this.ResolveMicrophone(preferredMic);
    }

    /// <summary>模型加载（以及在需要时下载）的目录。</summary>
    public string ModelsRoot { get; }

    /// <summary>当前选定的 ASR 模型。</summary>
    public ModelDescriptor CurrentModel => this.asr.CurrentModel;

    /// <summary>当前选定的录音设备（麦克风）。</summary>
    public DeviceInfo? CurrentMic => this.currentMic;

    /// <summary>识别状态。</summary>
    public AsrState State => this.asr.State;

    /// <summary>当前麦克风音量电平（dBFS）。</summary>
    public double CurrentRmsDb => this.mic.CurrentRmsDb;

    /// <summary>当前模型的文件是否存在于磁盘上。</summary>
    public bool IsCurrentModelAvailable => this.modelProvider.AreModelsAvailable(new ModelPaths(this.ModelsRoot, this.CurrentModel));

    /// <summary>听写过程中识别草稿更新时触发的事件。</summary>
    public event Action<string>? PreviewChanged;

    /// <summary>返回系统中活动麦克风的列表。</summary>
    public IReadOnlyList<DeviceInfo> EnumerateMicrophones() => this.mic.EnumerateDevices();

    /// <summary>检查指定模型是否已安装在 <see cref="ModelsRoot"/> 中。</summary>
    public bool IsModelInstalled(ModelDescriptor model) => new ModelPaths(this.ModelsRoot, model).IsComplete();

    /// <summary>按精确 ID、索引（从 1 开始）或名称子串选择麦克风。</summary>
    public DeviceInfo? SelectMicrophone(string query)
    {
        var devices = this.mic.EnumerateDevices();
        if (devices.Count == 0)
        {
            return null;
        }

        if (int.TryParse(query, out var oneBased) && oneBased >= 1 && oneBased <= devices.Count)
        {
            this.currentMic = devices[oneBased - 1];
            return this.currentMic;
        }

        var match = devices.FirstOrDefault(d =>
            d.Id.Equals(query, StringComparison.OrdinalIgnoreCase)
            || d.FriendlyName.Contains(query, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            this.currentMic = match;
        }

        return match;
    }

    /// <summary>当磁盘上缺少文件时，下载当前模型。</summary>
    public async Task EnsureModelAvailableAsync(IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        var paths = new ModelPaths(this.ModelsRoot, this.CurrentModel);
        if (!this.modelProvider.AreModelsAvailable(paths))
        {
            await this.modelProvider.EnsureDownloadedAsync(paths, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>切换活动的 ASR 模型（必要时下载），并加载到 ONNX Runtime 中。</summary>
    public async Task SwitchModelAsync(
        ModelDescriptor model,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var paths = new ModelPaths(this.ModelsRoot, model);
        if (!this.modelProvider.AreModelsAvailable(paths))
        {
            await this.modelProvider.EnsureDownloadedAsync(paths, progress, cancellationToken).ConfigureAwait(false);
        }

        await this.asr.SwitchModelAsync(model, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>开始从当前麦克风录制语音。</summary>
    public void StartDictation()
    {
        var micDevice = this.currentMic ?? this.ResolveMicrophone(null)
            ?? throw new InvalidOperationException("Не найден активный микрофон.");
        this.currentMic = micDevice;
        this.asr.StartCapture(micDevice.Id);
    }

    /// <summary>停止录制并返回最终的识别文本。</summary>
    public async Task<string> StopDictationAsync()
    {
        var result = await this.asr.StopAndRecognizeAsync().ConfigureAwait(false);
        return result?.Text.Trim() ?? string.Empty;
    }

    /// <summary>取消活动录制，不进行识别。</summary>
    public Task CancelDictationAsync() => this.asr.CancelCaptureAsync();

    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        this.asr.Dispose();
        this.httpClient.Dispose();
    }

    private DeviceInfo? ResolveMicrophone(string? preferred)
    {
        var devices = this.mic.EnumerateDevices();
        if (devices.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var match = devices.FirstOrDefault(d =>
                d.Id.Equals(preferred, StringComparison.OrdinalIgnoreCase)
                || d.FriendlyName.Contains(preferred, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return devices[0];
    }
}
