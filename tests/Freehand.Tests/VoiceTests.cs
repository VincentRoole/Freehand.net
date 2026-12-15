using Freehand.Agents.Host;
using Freehand.Voice.Asr;
using Freehand.Voice.Audio;
using Freehand.Voice.Models;
using Freehand.Voice.Terms;
using Xunit;

namespace Freehand.Tests;

/// <summary>Модульные тесты локального голосового ввода (модели, ASR-сервис, словарь, вставка в редактор).</summary>
public sealed class VoiceTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("freehand-voice-").FullName;

    public void Dispose() => Directory.Delete(this.tempDir, recursive: true);

    [Fact]
    public void ModelRoot_ResolvesExplicitThenEnvThenLocalAppData()
    {
        var explicitPath = Path.Combine(this.tempDir, "custom-models");
        var envPath = Path.Combine(this.tempDir, "env-models");

        Assert.Equal(Path.GetFullPath(explicitPath), ModelRoot.Resolve(explicitPath, _ => envPath));
        Assert.Equal(Path.GetFullPath(envPath), ModelRoot.Resolve(null, name => name == ModelRoot.EnvVarName ? envPath : null));

        var fallback = ModelRoot.Resolve(null, _ => null);
        Assert.EndsWith(Path.Combine("MyASR", "models"), fallback, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ModelSelection_PrefersInstalledModelFromMyAsrConfigOrDisk()
    {
        var modelsRoot = Path.Combine(this.tempDir, "models");
        CreateFakeModelFiles(modelsRoot, ModelCatalog.GigaAmV3E2eInt8);
        CreateFakeModelFiles(modelsRoot, ModelCatalog.GigaAmV3E2eFp32);

        var myAsrConfig = new MyAsrUserConfig(
            ModelId: ModelCatalog.GigaAmV3E2eInt8.Id,
            MicDeviceId: "mic-1",
            TermsEnabled: true,
            ModelSources: null);

        // Явный выбор перекрывает всё.
        var explicitChoice = MyAsrUserConfig.SelectModel(modelsRoot, ModelCatalog.GigaAmV3E2eFp32.Id, myAsrConfig);
        Assert.Equal(ModelCatalog.GigaAmV3E2eFp32.Id, explicitChoice.Id);

        // Без явного выбора берётся установленная модель из настроек MyASR.
        var fromMyAsr = MyAsrUserConfig.SelectModel(modelsRoot, null, myAsrConfig);
        Assert.Equal(ModelCatalog.GigaAmV3E2eInt8.Id, fromMyAsr.Id);

        // Без настроек MyASR берётся первая установленная на диске по приоритету каталога.
        var fromDisk = MyAsrUserConfig.SelectModel(modelsRoot, null, MyAsrUserConfig.Empty);
        Assert.Equal(ModelCatalog.GigaAmV3E2eFp32.Id, fromDisk.Id);

        // На пустом каталоге — модель по умолчанию.
        var emptyDir = Path.Combine(this.tempDir, "empty");
        var defaultChoice = MyAsrUserConfig.SelectModel(emptyDir, null, MyAsrUserConfig.Empty);
        Assert.Equal(ModelCatalog.Default.Id, defaultChoice.Id);
    }

    [Fact]
    public void MyAsrUserConfig_ParsesSettingsJson()
    {
        var path = Path.Combine(this.tempDir, "settings.json");
        File.WriteAllText(path, """
            {
              "MicDeviceId": "{mic-guid}",
              "TermsEnabled": false,
              "ModelId": "gigaam-v3-e2e-rnnt-fp32"
            }
            """);

        var cfg = MyAsrUserConfig.Load(path);
        Assert.Equal("gigaam-v3-e2e-rnnt-fp32", cfg.ModelId);
        Assert.Equal("{mic-guid}", cfg.MicDeviceId);
        Assert.False(cfg.TermsEnabled);
    }

    [Fact]
    public async Task AsrService_ProducesFinalResult_WithFakeMicAndEngine()
    {
        using var mic = new FakeLiveMicCapture();
        using var service = new AsrService(
            mic,
            _ => new FakeAsrEngine("привет постгрес"),
            ModelCatalog.GigaAmV3E2eInt8,
            text => TermDictionary.Parse("PostgreSQL | постгрес").Apply(text));

        service.StartCapture("fake-mic");
        Assert.Equal(AsrState.Recording, service.State);

        // Добавляем 0.5 секунды аудио (8000 сэмплов >= MinSamples 4800).
        mic.PushSamples(new float[8000]);

        var result = await service.StopAndRecognizeAsync();
        Assert.NotNull(result);
        Assert.Equal("привет PostgreSQL", result.Text);
        Assert.Equal(AsrState.Idle, service.State);
    }

    [Fact]
    public void TermDictionary_ReplacesAliasesRespectingWordBoundaries()
    {
        var dict = TermDictionary.Parse("""
            # Комментарий
            PostgreSQL | постгрес, постгрескуэл
            MyASR | май аср
            """);

        Assert.Equal("Подключи PostgreSQL и MyASR.", dict.Apply("Подключи постгрес и май аср."));
    }

    [Fact]
    public void InsertVoiceText_PreservesPrefixSuffixAndSpacing()
    {
        var (text1, cursor1) = OpenCodeConsole.InsertVoiceText(string.Empty, string.Empty, "  проверь тесты  ");
        Assert.Equal("проверь тесты", text1);
        Assert.Equal("проверь тесты".Length, cursor1);

        var (text2, cursor2) = OpenCodeConsole.InsertVoiceText("Пожалуйста", "в проекте", "запусти сборку");
        Assert.Equal("Пожалуйста запусти сборку в проекте", text2);
        Assert.Equal("Пожалуйста запусти сборку".Length, cursor2);

        var (text3, cursor3) = OpenCodeConsole.InsertVoiceText("Привет ", " мир", "агент");
        Assert.Equal("Привет агент мир", text3);
        Assert.Equal("Привет агент".Length, cursor3);
    }

    private static void CreateFakeModelFiles(string modelsRoot, ModelDescriptor model)
    {
        var paths = new ModelPaths(modelsRoot, model);
        Directory.CreateDirectory(paths.Root);
        foreach (var file in model.Files)
        {
            File.WriteAllBytes(paths.File(file.LocalName), [1, 2, 3]);
        }
    }

    private sealed class FakeLiveMicCapture : ILiveMicCapture
    {
        private readonly RecordingBuffer buffer = new();

        public double CurrentRmsDb => -20.0;

        public int CapturedSampleCount => this.buffer.SampleCount;

        public IReadOnlyList<DeviceInfo> EnumerateDevices() => [new DeviceInfo("fake-mic", "Fake Microphone")];

        public void Start(string deviceId) => this.buffer.Clear();

        public void PushSamples(float[] samples) => this.buffer.Append(samples);

        public float[] ReadSamples(int start, int count) => this.buffer.ReadSamples(start, count);

        public float[] StopAndDrain() => this.buffer.Drain();

        public void Dispose() => this.buffer.Clear();
    }

    private sealed class FakeAsrEngine(string text) : IAsrEngine
    {
        private readonly string text = text;

        public AsrResult Transcribe(ReadOnlySpan<float> pcm16kMono, TimeSpan audioDuration) =>
            new(this.text, audioDuration, TimeSpan.FromMilliseconds(5));

        public void Dispose()
        {
        }
    }
}
