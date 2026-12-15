using Freehand.Voice.Asr;
using Freehand.Voice.Audio;
using Freehand.Voice.Models;
using Freehand.Voice.Terms;

namespace Freehand.Voice;

/// <summary>Параметры инициализации голосового ввода.</summary>
public sealed record VoiceInputOptions(
    string? ModelsDirectory = null,
    string? ModelId = null,
    string? MicDeviceId = null,
    bool TermsEnabled = true);

/// <summary>Высокоуровневая сессия голосового ввода для консольного интерфейса Freehand.</summary>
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

    /// <summary>Каталог, из которого загружаются (и куда при необходимости скачиваются) модели.</summary>
    public string ModelsRoot { get; }

    /// <summary>Текущая выбранная ASR-модель.</summary>
    public ModelDescriptor CurrentModel => this.asr.CurrentModel;

    /// <summary>Текущее выбранное устройство записи (микрофон).</summary>
    public DeviceInfo? CurrentMic => this.currentMic;

    /// <summary>Состояние распознавания.</summary>
    public AsrState State => this.asr.State;

    /// <summary>Текущий уровень громкости микрофона в dBFS.</summary>
    public double CurrentRmsDb => this.mic.CurrentRmsDb;

    /// <summary>Есть ли файлы текущей модели на диске.</summary>
    public bool IsCurrentModelAvailable => this.modelProvider.AreModelsAvailable(new ModelPaths(this.ModelsRoot, this.CurrentModel));

    /// <summary>Событие обновления черновика распознавания во время диктовки.</summary>
    public event Action<string>? PreviewChanged;

    /// <summary>Возвращает список активных микрофонов системы.</summary>
    public IReadOnlyList<DeviceInfo> EnumerateMicrophones() => this.mic.EnumerateDevices();

    /// <summary>Проверяет, установлена ли указанная модель в <see cref="ModelsRoot"/>.</summary>
    public bool IsModelInstalled(ModelDescriptor model) => new ModelPaths(this.ModelsRoot, model).IsComplete();

    /// <summary>Выбирает микрофон по точному ID, индексу (1-based) или подстроке имени.</summary>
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

    /// <summary>Скачивает текущую модель при отсутствии файлов на диске.</summary>
    public async Task EnsureModelAvailableAsync(IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        var paths = new ModelPaths(this.ModelsRoot, this.CurrentModel);
        if (!this.modelProvider.AreModelsAvailable(paths))
        {
            await this.modelProvider.EnsureDownloadedAsync(paths, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Переключает активную ASR-модель (при необходимости скачивает её) и загружает в ONNX Runtime.</summary>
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

    /// <summary>Запускает запись речи с текущего микрофона.</summary>
    public void StartDictation()
    {
        var micDevice = this.currentMic ?? this.ResolveMicrophone(null)
            ?? throw new InvalidOperationException("Не найден активный микрофон.");
        this.currentMic = micDevice;
        this.asr.StartCapture(micDevice.Id);
    }

    /// <summary>Останавливает запись и возвращает финальный распознанный текст.</summary>
    public async Task<string> StopDictationAsync()
    {
        var result = await this.asr.StopAndRecognizeAsync().ConfigureAwait(false);
        return result?.Text.Trim() ?? string.Empty;
    }

    /// <summary>Отменяет активную запись без распознавания.</summary>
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
