namespace Freehand.Voice.Audio;

/// <summary>Потокобезопасный буфер 16 кГц mono PCM-пакетов для live-чтения и финального декодирования.</summary>
public sealed class RecordingBuffer
{
    private readonly Lock gate = new();
    private readonly List<float[]> packets = [];
    private readonly List<int> packetOffsets = [];
    private int sampleCount;

    public int SampleCount
    {
        get
        {
            lock (this.gate)
            {
                return this.sampleCount;
            }
        }
    }

    public void Append(float[] packet)
    {
        if (packet.Length == 0)
        {
            return;
        }

        lock (this.gate)
        {
            var end = checked(this.sampleCount + packet.Length);
            this.packetOffsets.Add(this.sampleCount);
            this.packets.Add(packet);
            this.sampleCount = end;
        }
    }

    public float[] ReadSamples(int start, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (this.gate)
        {
            if (start >= this.sampleCount || count == 0)
            {
                return [];
            }

            var audio = new float[Math.Min(count, this.sampleCount - start)];
            var index = this.packetOffsets.BinarySearch(start);
            if (index < 0)
            {
                index = ~index - 1;
            }

            var offset = start - this.packetOffsets[index];
            for (var written = 0; written < audio.Length; index++)
            {
                var packet = this.packets[index].AsSpan(offset);
                var length = Math.Min(packet.Length, audio.Length - written);
                packet[..length].CopyTo(audio.AsSpan(written));
                written += length;
                offset = 0;
            }

            return audio;
        }
    }

    public float[] Drain()
    {
        lock (this.gate)
        {
            var audio = this.ReadSamples(0, this.sampleCount);
            this.Clear();
            return audio;
        }
    }

    public void Clear()
    {
        lock (this.gate)
        {
            this.packets.Clear();
            this.packetOffsets.Clear();
            this.sampleCount = 0;
        }
    }
}
