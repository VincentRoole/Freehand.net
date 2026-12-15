using MathNet.Numerics.IntegralTransforms;
using SystemComplex = System.Numerics.Complex;

namespace Freehand.Voice.Features;

/// <summary>Вычисление спектра мощности |FFT(x * window)|² и 64-канальной log-mel спектрограммы для GigaAM.</summary>
public sealed class MelSpectrogramExtractor
{
    private const int SampleRate = 16000;
    private const int NFft = 320;
    private const int HopLength = 160;
    private const int NMels = 64;
    private const float MinEnergy = 1e-9f;

    private readonly float[] window;
    private readonly double[,] filterBank;

    public MelSpectrogramExtractor()
    {
        this.window = HannWindowPeriodic(NFft);
        this.filterBank = BuildHtkFilterBank(SampleRate, NFft, NMels);
    }

    public float[,] Extract(ReadOnlySpan<float> pcm)
    {
        if (pcm.Length < NFft)
        {
            return new float[0, NMels];
        }

        var frameCount = (pcm.Length - NFft) / HopLength + 1;
        var features = new float[frameCount, NMels];
        Span<float> spectrum = stackalloc float[NFft / 2 + 1];

        for (var i = 0; i < frameCount; i++)
        {
            ComputePowerSpectrum(pcm.Slice(i * HopLength, NFft), this.window, NFft, spectrum);
            for (var m = 0; m < NMels; m++)
            {
                double sum = 0;
                for (var k = 0; k < spectrum.Length; k++)
                {
                    sum += this.filterBank[m, k] * spectrum[k];
                }

                features[i, m] = (float)Math.Log(Math.Clamp(sum, MinEnergy, 1e9));
            }
        }

        return features;
    }

    private static void ComputePowerSpectrum(ReadOnlySpan<float> frame, ReadOnlySpan<float> window, int nFft, Span<float> output)
    {
        var buf = new SystemComplex[nFft];
        for (var i = 0; i < nFft; i++)
        {
            buf[i] = new SystemComplex(frame[i] * window[i], 0.0);
        }

        Fourier.Forward(buf, FourierOptions.Matlab);
        for (var k = 0; k <= nFft / 2; k++)
        {
            var re = (float)buf[k].Real;
            var im = (float)buf[k].Imaginary;
            output[k] = re * re + im * im;
        }
    }

    private static float[] HannWindowPeriodic(int n)
    {
        var w = new float[n];
        for (var i = 0; i < n; i++)
        {
            w[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n));
        }

        return w;
    }

    private static double[,] BuildHtkFilterBank(int sampleRate, int nFft, int nMels)
    {
        var nFreqs = nFft / 2 + 1;
        var fLowMel = 2595.0 * Math.Log10(1.0);
        var fHighMel = 2595.0 * Math.Log10(1.0 + (sampleRate / 2.0) / 700.0);

        var edgesHz = new double[nMels + 2];
        for (var i = 0; i < edgesHz.Length; i++)
        {
            var mel = fLowMel + (fHighMel - fLowMel) * i / (edgesHz.Length - 1);
            edgesHz[i] = 700.0 * (Math.Pow(10.0, mel / 2595.0) - 1.0);
        }

        var fb = new double[nMels, nFreqs];
        for (var m = 0; m < nMels; m++)
        {
            var left = edgesHz[m];
            var center = edgesHz[m + 1];
            var right = edgesHz[m + 2];
            for (var k = 0; k < nFreqs; k++)
            {
                var hz = (double)k * sampleRate / nFft;
                var rising = (hz - left) / (center - left);
                var falling = (right - hz) / (right - center);
                fb[m, k] = Math.Max(0, Math.Min(rising, falling));
            }
        }

        return fb;
    }
}
