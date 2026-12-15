using System.Diagnostics;
using Freehand.Voice.Features;
using Freehand.Voice.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Freehand.Voice.Asr;

/// <summary>Движок GigaAM RNN-T на ONNX Runtime (encoder + decoder + joint + greedy-декодер).</summary>
public sealed class GigaAmRnnTEngine : IAsrEngine
{
    private const int PredHidden = 320;

    private readonly MelSpectrogramExtractor features = new();
    private readonly InferenceSession encoder;
    private readonly InferenceSession decoder;
    private readonly InferenceSession joint;
    private readonly Vocabulary vocab;
    private readonly int maxSymbolsPerStep;
    private readonly string[] encoderInputNames;
    private readonly string[] decoderInputNames;
    private readonly string[] jointInputNames;

    private GigaAmRnnTEngine(ModelPaths paths)
    {
        this.vocab = Vocabulary.Load(paths.File(GigaAmFiles.Vocab));
        this.maxSymbolsPerStep = paths.Model.MaxSymbolsPerStep;

        using var opts = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_PARALLEL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
        };

        this.encoder = new InferenceSession(paths.File(GigaAmFiles.Encoder), opts);
        this.decoder = new InferenceSession(paths.File(GigaAmFiles.Decoder), opts);
        this.joint = new InferenceSession(paths.File(GigaAmFiles.Joint), opts);
        this.encoderInputNames = [.. this.encoder.InputMetadata.Keys];
        this.decoderInputNames = [.. this.decoder.InputMetadata.Keys];
        this.jointInputNames = [.. this.joint.InputMetadata.Keys];
    }

    public static GigaAmRnnTEngine Create(ModelPaths paths) => new(paths);

    public AsrResult Transcribe(ReadOnlySpan<float> pcm16kMono, TimeSpan audioDuration)
    {
        var sw = Stopwatch.StartNew();
        var mel = this.features.Extract(pcm16kMono);
        var timeSteps = mel.GetLength(0);
        if (timeSteps == 0)
        {
            return new AsrResult(string.Empty, audioDuration, sw.Elapsed);
        }

        var melBins = mel.GetLength(1);
        var inputData = new float[melBins * timeSteps];
        for (var t = 0; t < timeSteps; t++)
        {
            for (var m = 0; m < melBins; m++)
            {
                inputData[m * timeSteps + t] = mel[t, m];
            }
        }

        var encInputs = new[]
        {
            NamedOnnxValue.CreateFromTensor(this.encoderInputNames[0], new DenseTensor<float>(inputData, [1, melBins, timeSteps])),
            NamedOnnxValue.CreateFromTensor(this.encoderInputNames[1], new DenseTensor<long>(new long[] { timeSteps }, new[] { 1 })),
        };

        float[][] frames;
        using (var encResults = this.encoder.Run(encInputs))
        {
            var outArr = encResults.ToArray();
            var firstOut = outArr[0].AsTensor<float>();
            var dims = firstOut.Dimensions.ToArray();
            var arr = firstOut.ToArray();
            var outT = dims[2];
            var outD = dims[1];
            var encodedLen = outArr[1].AsTensor<int>()[0];
            var count = Math.Min(encodedLen, outT);

            frames = new float[count][];
            for (var t = 0; t < count; t++)
            {
                var frame = new float[outD];
                for (var d = 0; d < outD; d++)
                {
                    frame[d] = arr[d * outT + t];
                }

                frames[t] = frame;
            }
        }

        var tokens = new List<int>(64);
        var stateH = new float[PredHidden];
        var stateC = new float[PredHidden];
        var lastToken = this.vocab.BlankIndex;

        for (var t = 0; t < frames.Length; t++)
        {
            var emittedAtT = 0;
            while (emittedAtT < this.maxSymbolsPerStep)
            {
                var decInputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor(this.decoderInputNames[0], new DenseTensor<long>(new long[] { lastToken }, new[] { 1, 1 })),
                    NamedOnnxValue.CreateFromTensor(this.decoderInputNames[1], new DenseTensor<float>(stateH, [1, 1, PredHidden])),
                    NamedOnnxValue.CreateFromTensor(this.decoderInputNames[2], new DenseTensor<float>(stateC, [1, 1, PredHidden])),
                };

                float[] pred;
                float[] nextH;
                float[] nextC;
                using (var decResults = this.decoder.Run(decInputs))
                {
                    var arr = decResults.ToArray();
                    pred = new float[PredHidden];
                    Array.Copy(arr[0].AsTensor<float>().ToArray(), pred, PredHidden);
                    nextH = arr[1].AsTensor<float>().ToArray();
                    nextC = arr[2].AsTensor<float>().ToArray();
                }

                var jointInputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor(this.jointInputNames[0], new DenseTensor<float>(frames[t], [1, frames[t].Length, 1])),
                    NamedOnnxValue.CreateFromTensor(this.jointInputNames[1], new DenseTensor<float>(pred, [1, PredHidden, 1])),
                };

                int bestToken;
                using (var jointResults = this.joint.Run(jointInputs))
                {
                    var logits = jointResults[0].AsTensor<float>().ToArray();
                    bestToken = 0;
                    var bestVal = logits[0];
                    for (var i = 1; i < logits.Length; i++)
                    {
                        if (logits[i] > bestVal)
                        {
                            bestVal = logits[i];
                            bestToken = i;
                        }
                    }
                }

                if (bestToken == this.vocab.BlankIndex)
                {
                    break;
                }

                tokens.Add(bestToken);
                lastToken = bestToken;
                stateH = nextH;
                stateC = nextC;
                emittedAtT++;
            }
        }

        return new AsrResult(this.vocab.Decode(tokens), audioDuration, sw.Elapsed);
    }

    public void Dispose()
    {
        this.encoder.Dispose();
        this.decoder.Dispose();
        this.joint.Dispose();
    }
}
