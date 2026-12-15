namespace Freehand.Voice.Audio;

/// <summary>Активное устройство записи звука (микрофон).</summary>
public sealed record DeviceInfo(string Id, string FriendlyName)
{
    public override string ToString() => this.FriendlyName;
}

/// <summary>Захват звука с микрофона в формате 16 кГц mono float PCM.</summary>
public interface IMicCapture : IDisposable
{
    IReadOnlyList<DeviceInfo> EnumerateDevices();

    void Start(string deviceId);

    /// <summary>Останавливает запись, возвращает 16 кГц mono float PCM и очищает буфер.</summary>
    float[] StopAndDrain();

    /// <summary>Текущий уровень сигнала в dBFS.</summary>
    double CurrentRmsDb { get; }
}

/// <summary>Расширение <see cref="IMicCapture"/> с чтением накопленных сэмплов во время записи (для live-превью).</summary>
public interface ILiveMicCapture : IMicCapture
{
    int CapturedSampleCount { get; }

    float[] ReadSamples(int start, int count);
}
