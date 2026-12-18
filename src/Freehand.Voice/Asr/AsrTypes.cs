namespace Freehand.Voice.Asr;

/// <summary>语音识别结果。</summary>
public sealed record AsrResult(string Text, TimeSpan AudioDuration, TimeSpan RecognitionTime);

/// <summary>语音识别服务的状态。</summary>
public enum AsrState
{
    Idle,
    Recording,
    Decoding,
}

/// <summary>基于 16 kHz mono PCM 的语音识别引擎。</summary>
public interface IAsrEngine : IDisposable
{
    AsrResult Transcribe(ReadOnlySpan<float> pcm16kMono, TimeSpan audioDuration);
}
