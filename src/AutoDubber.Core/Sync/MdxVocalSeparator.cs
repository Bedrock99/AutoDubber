using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AutoDubber.Core.Sync;

/// <summary>
/// Runs UVR MDX-Net ONNX vocal/dialogue removal (Inst_HQ_5) in pure C# via DirectML (GPU) with CPU fallback,
/// reconstructing vocal-free M&amp;E (Music &amp; SFX) audio for ultra-clean FFT alignment.
/// </summary>
public sealed class MdxVocalSeparator : IDisposable
{
    public const int ModelSampleRate = 44100;
    public const int Nfft = 5120;
    public const int HopLength = 1024;
    public const int DimF = 2560;
    public const int DimT = 256;
    private const int Trim = Nfft / 2; // 2560 samples
    private const int ChunkSize = HopLength * (DimT - 1); // 261,120 samples (~5.92 s)
    private const int ChunkMargin = 4096;

    // Bluestein FFT precomputed tables for N = 5120 inside radix-2 M = 16384
    private const int BluesteinM = 16384;
    private static readonly float[] HannWindow = BuildPeriodicHannWindow(Nfft);
    private static readonly Complex[] BluesteinChirp = BuildChirp(Nfft);
    private static readonly Complex[] BluesteinKernelFft = BuildKernelFft(Nfft, BluesteinM);

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _outputName;
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);

    private MdxVocalSeparator(InferenceSession session)
    {
        _session = session;
        _inputName = session.InputMetadata.Keys.First();
        _outputName = session.OutputMetadata.Keys.First();
    }

    public bool IsGpuAccelerated { get; private set; }

    public static MdxVocalSeparator Load(string onnxModelPath)
    {
        if (string.IsNullOrWhiteSpace(onnxModelPath) || !File.Exists(onnxModelPath))
        {
            throw new FileNotFoundException("MDX-Net ONNX model file not found.", onnxModelPath);
        }

        try
        {
            var dmlOpts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                EnableMemoryPattern = false,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
            };
            dmlOpts.AppendExecutionProvider_DML(0);
            var dmlSession = new InferenceSession(onnxModelPath, dmlOpts);
            return new MdxVocalSeparator(dmlSession) { IsGpuAccelerated = true };
        }
        catch
        {
            var cpuOpts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            var cpuSession = new InferenceSession(onnxModelPath, cpuOpts);
            return new MdxVocalSeparator(cpuSession) { IsGpuAccelerated = false };
        }
    }

    /// <summary>
    /// Removes vocals/speech from interleaved 44.1 kHz stereo float PCM and returns 8 kHz mono 16-bit PCM.
    /// </summary>
    public async Task<short[]> SeparateToMono8kAsync(
        float[] interleavedStereo44k,
        CancellationToken cancellationToken = default)
    {
        int totalFrames = interleavedStereo44k.Length / 2;
        if (totalFrames == 0)
        {
            return [];
        }

        var left = new float[totalFrames];
        var right = new float[totalFrames];
        for (int i = 0; i < totalFrames; i++)
        {
            left[i] = interleavedStereo44k[i * 2];
            right[i] = interleavedStereo44k[(i * 2) + 1];
        }

        (float[] instLeft, float[] instRight) = await SeparateStereoChannelsAsync(left, right, cancellationToken).ConfigureAwait(false);
        return Downmix44kToMono8kS16(instLeft, instRight);
    }

    public async Task<(float[] Left, float[] Right)> SeparateStereoChannelsAsync(
        float[] left,
        float[] right,
        CancellationToken cancellationToken = default)
    {
        int nSamples = Math.Min(left.Length, right.Length);
        if (nSamples == 0)
        {
            return ([], []);
        }

        var outLeft = new float[nSamples];
        var outRight = new float[nSamples];

        int step = ChunkSize - (2 * ChunkMargin);
        var specBuffer = new float[4 * DimF * DimT];
        var inputShape = new[] { 1, 4, DimF, DimT };

        await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int start = 0; start < nSamples; start += step)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var chunkL = new float[ChunkSize];
                var chunkR = new float[ChunkSize];
                int copyLen = Math.Min(ChunkSize, nSamples - start);
                Array.Copy(left, start, chunkL, 0, copyLen);
                Array.Copy(right, start, chunkR, 0, copyLen);

                ComputeStereoStftIntoTensor(chunkL, chunkR, specBuffer);
                var tensor = new DenseTensor<float>(specBuffer, inputShape);

                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session.Run([
                    NamedOnnxValue.CreateFromTensor(_inputName, tensor)
                ]);

                ReadOnlySpan<float> outSpec = outputs.First(o => o.Name == _outputName).AsTensor<float>().ToArray();
                (float[] recL, float[] recR) = ReconstructStereoIstftFromTensor(outSpec, ChunkSize);

                int keepStart = start == 0 ? 0 : ChunkMargin;
                int keepEnd = start + step >= nSamples ? copyLen : Math.Min(copyLen, ChunkSize - ChunkMargin);
                for (int i = keepStart; i < keepEnd; i++)
                {
                    int dst = start + i;
                    outLeft[dst] = recL[i];
                    outRight[dst] = recR[i];
                }

                if (start + copyLen >= nSamples)
                {
                    break;
                }
            }
        }
        finally
        {
            _inferenceLock.Release();
        }

        return (outLeft, outRight);
    }

    internal static void ComputeStereoStftIntoTensor(
        float[] left,
        float[] right,
        float[] tensor4Plane)
    {
        // Expected length: ChunkSize = HopLength * (DimT - 1) => DimT frames when padded with Trim = Nfft / 2
        int planeStride = DimF * DimT;
        Array.Clear(tensor4Plane);

        ProcessChannelStft(left, tensor4Plane, planeOffsetReal: 0, planeOffsetImag: planeStride);
        ProcessChannelStft(right, tensor4Plane, planeOffsetReal: planeStride * 2, planeOffsetImag: planeStride * 3);
    }

    internal static (float[] Left, float[] Right) ReconstructStereoIstftFromTensor(
        ReadOnlySpan<float> tensor4Plane,
        int outputLength)
    {
        int planeStride = DimF * DimT;
        float[] left = ProcessChannelIstft(tensor4Plane, 0, planeStride, outputLength);
        float[] right = ProcessChannelIstft(tensor4Plane, planeStride * 2, planeStride * 3, outputLength);
        return (left, right);
    }

    private static void ProcessChannelStft(
        float[] signal,
        float[] tensor,
        int planeOffsetReal,
        int planeOffsetImag)
    {
        int n = signal.Length;
        Parallel.For(0, DimT, frame =>
        {
            var work = new Complex[BluesteinM];
            int center = frame * HopLength;
            int winStart = center - Trim;

            for (int k = 0; k < Nfft; k++)
            {
                int srcIdx = ReflectIndex(winStart + k, n);
                work[k] = new Complex(signal[srcIdx] * HannWindow[k], 0.0);
            }

            ForwardBluesteinNInPlace(work);

            for (int f = 0; f < DimF; f++)
            {
                int outIdx = (f * DimT) + frame;
                tensor[planeOffsetReal + outIdx] = (float)work[f].Real;
                tensor[planeOffsetImag + outIdx] = (float)work[f].Imaginary;
            }
        });
    }

    private static float[] ProcessChannelIstft(
        ReadOnlySpan<float> tensor,
        int planeOffsetReal,
        int planeOffsetImag,
        int outputLength)
    {
        int paddedLen = outputLength + (2 * Trim);
        var accum = new double[paddedLen];
        var winSum = new double[paddedLen];

        // Copy read-only span once into array so Parallel.For can compute frames concurrently
        var specReal = tensor.Slice(planeOffsetReal, DimF * DimT).ToArray();
        var specImag = tensor.Slice(planeOffsetImag, DimF * DimT).ToArray();

        var frameBuffers = new double[DimT][];
        Parallel.For(0, DimT, frame =>
        {
            var work = new Complex[BluesteinM];
            for (int f = 0; f < DimF; f++)
            {
                int idx = (f * DimT) + frame;
                var val = new Complex(specReal[idx], specImag[idx]);
                work[f] = val;
                if (f > 0 && f < Nfft / 2)
                {
                    work[Nfft - f] = Complex.Conjugate(val);
                }
            }

            InverseBluesteinNInPlace(work);

            var timeBuf = new double[Nfft];
            for (int k = 0; k < Nfft; k++)
            {
                timeBuf[k] = work[k].Real * HannWindow[k];
            }
            frameBuffers[frame] = timeBuf;
        });

        for (int frame = 0; frame < DimT; frame++)
        {
            double[] timeBuf = frameBuffers[frame];
            int offset = frame * HopLength;
            for (int k = 0; k < Nfft; k++)
            {
                accum[offset + k] += timeBuf[k];
                winSum[offset + k] += HannWindow[k] * HannWindow[k];
            }
        }

        var result = new float[outputLength];
        for (int i = 0; i < outputLength; i++)
        {
            double w = winSum[Trim + i];
            result[i] = w > 1e-8 ? (float)(accum[Trim + i] / w) : 0f;
        }

        return result;
    }

    internal static void ForwardBluesteinNInPlace(Complex[] workM)
    {
        Array.Clear(workM, Nfft, BluesteinM - Nfft);
        for (int n = 0; n < Nfft; n++)
        {
            workM[n] *= BluesteinChirp[n];
        }

        FastFft.Transform(workM, inverse: false);
        for (int k = 0; k < BluesteinM; k++)
        {
            workM[k] *= BluesteinKernelFft[k];
        }

        FastFft.Transform(workM, inverse: true);
        for (int k = 0; k < Nfft; k++)
        {
            workM[k] *= BluesteinChirp[k];
        }
    }

    internal static void InverseBluesteinNInPlace(Complex[] workM)
    {
        for (int k = 0; k < Nfft; k++)
        {
            workM[k] = Complex.Conjugate(workM[k]);
        }

        ForwardBluesteinNInPlace(workM);
        const double invN = 1.0 / Nfft;
        for (int n = 0; n < Nfft; n++)
        {
            workM[n] = Complex.Conjugate(workM[n]) * invN;
        }
    }

    internal static short[] Downmix44kToMono8kS16(float[] left44k, float[] right44k)
    {
        int srcLen = Math.Min(left44k.Length, right44k.Length);
        if (srcLen == 0)
        {
            return [];
        }

        double ratio = ModelSampleRate / (double)AutoSyncAnalyzer.AnalysisSampleRate; // 44100 / 8000 = 5.5125
        int outLen = Math.Max(1, (int)(srcLen / ratio));
        var dst = new short[outLen];

        for (int i = 0; i < outLen; i++)
        {
            double s0 = i * ratio;
            double s1 = Math.Min(srcLen, (i + 1) * ratio);
            int i0 = Math.Clamp((int)Math.Floor(s0), 0, srcLen - 1);
            int i1 = Math.Clamp((int)Math.Ceiling(s1), i0 + 1, srcLen);

            double sum = 0.0;
            for (int s = i0; s < i1; s++)
            {
                sum += 0.5 * (left44k[s] + right44k[s]);
            }

            double avg = sum / (i1 - i0);
            int scaled = (int)Math.Round(avg * 32767.0);
            dst[i] = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }

        return dst;
    }

    private static int ReflectIndex(int idx, int length)
    {
        if (length <= 1) return 0;
        while (idx < 0 || idx >= length)
        {
            if (idx < 0) idx = -idx;
            if (idx >= length) idx = (2 * length) - 2 - idx;
        }
        return idx;
    }

    private static float[] BuildPeriodicHannWindow(int n)
    {
        var w = new float[n];
        for (int i = 0; i < n; i++)
        {
            w[i] = (float)(0.5 * (1.0 - Math.Cos((2.0 * Math.PI * i) / n)));
        }
        return w;
    }

    private static Complex[] BuildChirp(int n)
    {
        var chirp = new Complex[n];
        long twoN = 2L * n;
        for (int k = 0; k < n; k++)
        {
            long k2 = ((long)k * k) % twoN;
            double angle = -Math.PI * k2 / n;
            chirp[k] = new Complex(Math.Cos(angle), Math.Sin(angle));
        }
        return chirp;
    }

    private static Complex[] BuildKernelFft(int n, int m)
    {
        var kernel = new Complex[m];
        long twoN = 2L * n;
        kernel[0] = Complex.One;
        for (int k = 1; k < n; k++)
        {
            long k2 = ((long)k * k) % twoN;
            double angle = Math.PI * k2 / n;
            var val = new Complex(Math.Cos(angle), Math.Sin(angle));
            kernel[k] = val;
            kernel[m - k] = val;
        }

        FastFft.Transform(kernel, inverse: false);
        return kernel;
    }

    public void Dispose()
    {
        _session.Dispose();
        _inferenceLock.Dispose();
    }
}
