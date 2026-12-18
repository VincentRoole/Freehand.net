namespace Freehand.Voice.Audio;

/// <summary>当前活跃的音频录制设备（麦克风）。</summary>
public sealed record DeviceInfo(string Id, string FriendlyName)
{
    public override string ToString() => this.FriendlyName;
}

/// <summary>以 16 kHz mono float PCM 格式从麦克风采集音频。</summary>
public interface IMicCapture : IDisposable
{
    IReadOnlyList<DeviceInfo> EnumerateDevices();

    void Start(string deviceId);

    /// <summary>停止录制，返回 16 kHz mono float PCM 并清空缓冲区。</summary>
    float[] StopAndDrain();

    /// <summary>当前信号电平，单位为 dBFS。</summary>
    double CurrentRmsDb { get; }
}

/// <summary><see cref="IMicCapture"/> 的扩展，支持在录制期间读取已累积的采样（用于实时预览）。</summary>
public interface ILiveMicCapture : IMicCapture
{
    int CapturedSampleCount { get; }

    float[] ReadSamples(int start, int count);
}
