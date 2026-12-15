using System.Diagnostics;
using Freehand.Voice.Audio;
using Freehand.Voice.Models;

namespace Freehand.Voice.Asr;

/// <summary>Управляет записью с микрофона, фоновым live-превью и финальным распознаванием.</summary>
public sealed class AsrService : IDisposable
{
    private const int SampleRate = 16_000;
    private const int MinSamples = SampleRate * 3 / 10;
    private const int MaxChunk = SampleRate * 25;

    private readonly IMicCapture mic;
    private readonly Func<ModelDescriptor, IAsrEngine> engineFactory;
    private readonly Func<string, string> postProcess;
    private readonly SemaphoreSlim engineLock = new(1, 1);
    private readonly Lock captureGate = new();

    private IAsrEngine? engine;
    private volatile bool disposed;
    private RecordingSession? session;

    public AsrService(
        IMicCapture mic,
        Func<ModelDescriptor, IAsrEngine> engineFactory,
        ModelDescriptor initialModel,
        Func<string, string>? postProcess = null)
    {
        this.mic = mic;
        this.engineFactory = engineFactory;
        this.CurrentModel = initialModel;
        this.postProcess = postProcess ?? (text => text);
    }

    public AsrState State { get; private set; } = AsrState.Idle;

    public ModelDescriptor CurrentModel { get; private set; }

    public event Action<AsrState>? StateChanged;

    public event Action<string>? PreviewReady;

    public event Action<AsrResult>? ResultReady;

    public event Action<Exception>? Failed;

    public void StartCapture(string deviceId)
    {
        lock (this.captureGate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (this.session is not null)
            {
                return;
            }

            this.mic.Start(deviceId);
            var current = this.session = new RecordingSession();
            if (this.mic is ILiveMicCapture live)
            {
                var cancellation = current.Stop.Token;
                current.Worker = Task.Run(() => this.PreviewLoopAsync(live, current, cancellation));
            }

            this.SetState(AsrState.Recording);
        }
    }

    public async Task WarmupAsync(CancellationToken cancellationToken = default)
    {
        await this.engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.disposed || this.engine is not null)
            {
                return;
            }

            var model = this.CurrentModel;
            this.engine = await Task.Run(() => this.engineFactory(model), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.engineLock.Release();
        }
    }

    public async Task SwitchModelAsync(ModelDescriptor model, CancellationToken cancellationToken = default)
    {
        if (this.State != AsrState.Idle)
        {
            throw new InvalidOperationException("Модель нельзя менять во время записи или распознавания.");
        }

        await this.engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.disposed)
            {
                return;
            }

            if (model.Id == this.CurrentModel.Id && this.engine is not null)
            {
                return;
            }

            var previous = this.engine;
            this.engine = null;
            previous?.Dispose();

            var built = await Task.Run(() => this.engineFactory(model), cancellationToken).ConfigureAwait(false);
            this.engine = built;
            this.CurrentModel = model;
        }
        finally
        {
            this.engineLock.Release();
        }
    }

    public Task<AsrResult?> StopAndRecognizeAsync()
    {
        lock (this.captureGate)
        {
            var current = this.session;
            if (current is null || this.disposed)
            {
                return Task.FromResult<AsrResult?>(null);
            }

            if (current.Finish is not null)
            {
                return current.Finish;
            }

            current.Stop.Cancel();
            float[] pcm;
            try
            {
                pcm = this.mic.StopAndDrain();
            }
            catch (Exception ex)
            {
                this.Failed?.Invoke(ex);
                pcm = [];
            }

            if (pcm.Length < MinSamples && current.Worker.IsCompleted)
            {
                this.EndSession(current);
                return Task.FromResult<AsrResult?>(null);
            }

            current.Finish = Task.Run(() => this.FinishRecordingAsync(current, pcm));
            if (pcm.Length >= MinSamples)
            {
                this.SetState(AsrState.Decoding);
            }

            return current.Finish;
        }
    }

    public async Task CancelCaptureAsync()
    {
        RecordingSession? current;
        Task worker;
        lock (this.captureGate)
        {
            current = this.session;
            if (current is null)
            {
                return;
            }

            current.Stop.Cancel();
            worker = current.Worker;
            try
            {
                this.mic.StopAndDrain();
            }
            catch
            {
                // При отмене игнорируем ошибки остановки устройства.
            }
        }

        try
        {
            await worker.ConfigureAwait(false);
        }
        catch
        {
            // Отмена фонового цикла превью.
        }

        lock (this.captureGate)
        {
            if (ReferenceEquals(this.session, current))
            {
                this.EndSession(current);
            }
        }
    }

    public static AsrResult TranscribeRecording(IAsrEngine engine, ReadOnlySpan<float> pcm)
    {
        var duration = TimeSpan.FromSeconds(pcm.Length / (double)SampleRate);
        if (pcm.Length <= MaxChunk)
        {
            return engine.Transcribe(pcm, duration);
        }

        var clock = Stopwatch.StartNew();
        var parts = new List<string>();
        while (!pcm.IsEmpty)
        {
            var length = pcm.Length <= MaxChunk ? pcm.Length : FindQuietBoundary(pcm);
            var result = engine.Transcribe(pcm[..length], TimeSpan.FromSeconds(length / (double)SampleRate));
            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                parts.Add(result.Text.Trim());
            }

            pcm = pcm[length..];
        }

        return new AsrResult(string.Join(" ", parts), duration, clock.Elapsed);
    }

    public void Dispose()
    {
        Task pending;
        lock (this.captureGate)
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            this.session?.Stop.Cancel();
            pending = this.session?.Finish ?? this.session?.Worker ?? Task.CompletedTask;
            this.mic.Dispose();
        }

        try
        {
            pending.GetAwaiter().GetResult();
        }
        catch
        {
            // Завершение при Dispose.
        }

        this.engineLock.Wait();
        try
        {
            this.engine?.Dispose();
            this.engine = null;
        }
        finally
        {
            this.engineLock.Release();
        }

        lock (this.captureGate)
        {
            if (this.session is { Finish: null } current)
            {
                this.EndSession(current);
            }
        }
    }

    private async Task PreviewLoopAsync(ILiveMicCapture live, RecordingSession current, CancellationToken cancellation)
    {
        var lastEnd = 0;
        try
        {
            while (true)
            {
                float[]? pcm = null;
                lock (this.captureGate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var end = live.CapturedSampleCount;
                    var available = end - current.CommittedSamples;
                    var readyToCommit = available >= MaxChunk + SampleRate;
                    var count = readyToCommit ? MaxChunk + SampleRate : Math.Min(available, MaxChunk);
                    if (readyToCommit || current.CommittedSamples + count - lastEnd >= 2 * SampleRate)
                    {
                        pcm = live.ReadSamples(current.CommittedSamples, count);
                        lastEnd = current.CommittedSamples + pcm.Length;
                    }
                }

                if (pcm is null)
                {
                    await Task.Delay(200, cancellation).ConfigureAwait(false);
                    continue;
                }

                var boundary = pcm.Length >= MaxChunk + SampleRate ? FindQuietBoundary(pcm) : 0;
                var length = boundary > 0 ? boundary : pcm.Length;

                await this.engineLock.WaitAsync(cancellation).ConfigureAwait(false);
                AsrResult decoded;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    this.engine ??= this.engineFactory(this.CurrentModel);
                    var audio = pcm.AsSpan(0, length);
                    var audioDuration = TimeSpan.FromSeconds(length / (double)SampleRate);
                    decoded = this.engine.Transcribe(audio, audioDuration);
                }
                finally
                {
                    this.engineLock.Release();
                }

                lock (this.captureGate)
                {
                    var preview = JoinText(current.CommittedText, decoded.Text);
                    if (boundary > 0)
                    {
                        current.CommittedText = preview;
                        current.CommittedSamples += length;
                        current.CommittedTime += decoded.RecognitionTime;
                        lastEnd = current.CommittedSamples;
                    }

                    if (!cancellation.IsCancellationRequested)
                    {
                        this.PreviewReady?.Invoke(this.postProcess(preview));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch
        {
            // Ошибка live-превью не прерывает запись: финальный проход обработает звук целиком.
        }
    }

    private async Task<AsrResult?> FinishRecordingAsync(RecordingSession current, float[] pcm)
    {
        try
        {
            await current.Worker.ConfigureAwait(false);
            if (pcm.Length < MinSamples || this.disposed)
            {
                return null;
            }

            AsrResult result;
            await this.engineLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (this.disposed)
                {
                    return null;
                }

                this.engine ??= this.engineFactory(this.CurrentModel);
                result = TranscribeRecording(this.engine, pcm.AsSpan(current.CommittedSamples));
                if (current.CommittedSamples != 0)
                {
                    result = new AsrResult(
                        JoinText(current.CommittedText, result.Text),
                        TimeSpan.FromSeconds(pcm.Length / (double)SampleRate),
                        current.CommittedTime + result.RecognitionTime);
                }
            }
            finally
            {
                this.engineLock.Release();
            }

            var processed = result with { Text = this.postProcess(result.Text) };
            lock (this.captureGate)
            {
                if (!this.disposed)
                {
                    this.ResultReady?.Invoke(processed);
                }
            }

            return processed;
        }
        catch (Exception ex)
        {
            lock (this.captureGate)
            {
                if (!this.disposed)
                {
                    this.Failed?.Invoke(ex);
                }
            }

            throw;
        }
        finally
        {
            lock (this.captureGate)
            {
                this.EndSession(current);
            }
        }
    }

    private void EndSession(RecordingSession current)
    {
        current.Stop.Dispose();
        this.session = null;
        this.SetState(AsrState.Idle);
    }

    private void SetState(AsrState state)
    {
        if (this.State == state)
        {
            return;
        }

        this.State = state;
        this.StateChanged?.Invoke(state);
    }

    private static string JoinText(string prefix, string suffix) =>
        string.IsNullOrWhiteSpace(suffix)
            ? prefix
            : prefix.Length == 0 ? suffix.Trim() : prefix + " " + suffix.Trim();

    private static int FindQuietBoundary(ReadOnlySpan<float> pcm)
    {
        const int frame = SampleRate / 10;
        var end = Math.Min(MaxChunk, pcm.Length - SampleRate);
        var boundary = end;
        var lowestEnergy = double.PositiveInfinity;
        for (var stop = end; stop >= MaxChunk - 5 * SampleRate + frame; stop -= frame)
        {
            double energy = 0;
            foreach (var value in pcm.Slice(stop - frame, frame))
            {
                energy += value * value;
            }

            if (energy < lowestEnergy)
            {
                lowestEnergy = energy;
                boundary = stop - frame / 2;
            }
        }

        return boundary;
    }

    private sealed class RecordingSession
    {
        public readonly CancellationTokenSource Stop = new();
        public Task Worker = Task.CompletedTask;
        public Task<AsrResult?>? Finish;
        public int CommittedSamples;
        public string CommittedText = string.Empty;
        public TimeSpan CommittedTime;
    }
}
