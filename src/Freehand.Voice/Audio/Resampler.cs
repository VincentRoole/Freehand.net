using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Freehand.Voice.Audio;

/// <summary>Преобразует произвольный float-PCM поток в 16 кГц mono float ([-1, 1]).</summary>
public static class Resampler
{
    public static float[] ToMono16k(WaveFormat sourceFormat, ReadOnlySpan<float> samples)
    {
        if (sourceFormat.SampleRate == 16000 && sourceFormat.Channels == 1)
        {
            return samples.ToArray();
        }

        using var ms = new MemoryStream(samples.Length * sizeof(float));
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var s in samples)
            {
                bw.Write(s);
            }

            bw.Flush();
        }

        ms.Position = 0;
        var floatFormat = WaveFormat.CreateIeeeFloatWaveFormat(sourceFormat.SampleRate, sourceFormat.Channels);
        using var rawStream = new RawSourceWaveStream(ms, floatFormat);
        var raw = rawStream.ToSampleProvider();

        ISampleProvider mono = sourceFormat.Channels == 1
            ? raw
            : new StereoToMonoSampleProvider(raw) { LeftVolume = 0.5f, RightVolume = 0.5f };

        var resampled = sourceFormat.SampleRate == 16000
            ? mono
            : new WdlResamplingSampleProvider(mono, 16000);

        var output = new List<float>(samples.Length);
        var buffer = new float[8192];
        int read;
        while ((read = resampled.Read(buffer.AsSpan())) > 0)
        {
            output.AddRange(buffer.AsSpan(0, read));
        }

        return [.. output];
    }
}
