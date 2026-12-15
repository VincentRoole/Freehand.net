namespace Freehand.Voice.Asr;

/// <summary>Результат распознавания речи.</summary>
public sealed record AsrResult(string Text, TimeSpan AudioDuration, TimeSpan RecognitionTime);

/// <summary>Состояние сервиса распознавания речи.</summary>
public enum AsrState
{
    Idle,
    Recording,
    Decoding,
}

/// <summary>Движок распознавания речи по 16 кГц mono PCM.</summary>
public interface IAsrEngine : IDisposable
{
    AsrResult Transcribe(ReadOnlySpan<float> pcm16kMono, TimeSpan audioDuration);
}
