using System.Numerics;

namespace AutoDubber.Core.Sync;

/// <summary>
/// Self-contained Radix-2 Cooley-Tukey FFT and normalized cross-correlation utilities.
/// </summary>
public static class FastFft
{
    public static int NextPowerOfTwo(int value)
    {
        if (value <= 1) return 1;
        int p = 1;
        while (p < value)
        {
            p <<= 1;
        }
        return p;
    }

    public static void Transform(Complex[] buffer, bool inverse = false)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int n = buffer.Length;
        if (n <= 1) return;
        if ((n & (n - 1)) != 0)
        {
            throw new ArgumentException("FFT buffer length must be a power of two.", nameof(buffer));
        }

        // Bit-reversal permutation
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;

            if (i < j)
            {
                (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
            }
        }

        double sign = inverse ? 1.0 : -1.0;
        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = sign * (2.0 * Math.PI / len);
            var wLen = new Complex(Math.Cos(angle), Math.Sin(angle));
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                Complex w = Complex.One;
                for (int j = 0; j < half; j++)
                {
                    Complex u = buffer[i + j];
                    Complex v = buffer[i + j + half] * w;
                    buffer[i + j] = u + v;
                    buffer[i + j + half] = u - v;
                    w *= wLen;
                }
            }
        }

        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++)
            {
                buffer[i] *= invN;
            }
        }
    }

    /// <summary>
    /// Finds the lag index <c>k</c> in <c>[0 .. search.Length - reference.Length]</c>
    /// that maximizes normalized cross-correlation between <paramref name="reference"/> and <c>search[k..]</c>.
    /// </summary>
    public static (int BestIndex, double PeakNcc, double ZScore) FindBestNormalizedMatch(
        ReadOnlySpan<double> reference,
        ReadOnlySpan<double> search)
    {
        (int bestIdx, _, double peakNcc, double zScore) = FindBestNormalizedMatchSubSample(reference, search);
        return (bestIdx, peakNcc, zScore);
    }

    /// <summary>
    /// Finds both integer lag and 3-point parabolic sub-sample lag maximizing normalized cross-correlation.
    /// </summary>
    public static (int BestIndex, double SubSampleIndex, double PeakNcc, double ZScore) FindBestNormalizedMatchSubSample(
        ReadOnlySpan<double> reference,
        ReadOnlySpan<double> search)
    {
        if (reference.IsEmpty || search.Length < reference.Length)
        {
            return (0, 0.0, 0.0, 0.0);
        }

        int m = reference.Length;
        int n = search.Length;
        int validCount = n - m + 1;

        double refEnergy = 0.0;
        for (int i = 0; i < m; i++)
        {
            refEnergy += reference[i] * reference[i];
        }

        if (refEnergy <= 1e-12)
        {
            return (0, 0.0, 0.0, 0.0);
        }

        // Prefix sum of squared search samples for O(1) window energy normalization
        var prefixSq = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            prefixSq[i + 1] = prefixSq[i] + (search[i] * search[i]);
        }

        int fftLen = NextPowerOfTwo(n + m);
        var fa = new Complex[fftLen];
        var fb = new Complex[fftLen];

        for (int i = 0; i < n; i++)
        {
            fa[i] = new Complex(search[i], 0.0);
        }

        for (int i = 0; i < m; i++)
        {
            fb[i] = new Complex(reference[i], 0.0);
        }

        Transform(fa, inverse: false);
        Transform(fb, inverse: false);

        for (int i = 0; i < fftLen; i++)
        {
            fa[i] *= Complex.Conjugate(fb[i]);
        }

        Transform(fa, inverse: true);

        int bestIdx = 0;
        double bestNcc = -1.0;
        double sum = 0.0;
        double sumSq = 0.0;
        var nccValues = new double[validCount];

        for (int k = 0; k < validCount; k++)
        {
            double winEnergy = prefixSq[k + m] - prefixSq[k];
            double denom = Math.Sqrt(refEnergy * Math.Max(winEnergy, 1e-12));
            double ncc = denom > 1e-12 ? fa[k].Real / denom : 0.0;
            nccValues[k] = ncc;

            sum += ncc;
            sumSq += ncc * ncc;

            if (ncc > bestNcc)
            {
                bestNcc = ncc;
                bestIdx = k;
            }
        }

        double subSampleIdx = bestIdx;
        if (bestIdx > 0 && bestIdx < validCount - 1)
        {
            double y0 = nccValues[bestIdx - 1];
            double y1 = nccValues[bestIdx];
            double y2 = nccValues[bestIdx + 1];
            double denom = 2.0 * (y0 - (2.0 * y1) + y2);
            if (Math.Abs(denom) > 1e-9)
            {
                double delta = Math.Clamp((y0 - y2) / denom, -0.5, 0.5);
                subSampleIdx = bestIdx + delta;
            }
        }

        double mean = sum / validCount;
        double variance = Math.Max(0.0, (sumSq / validCount) - (mean * mean));
        double std = Math.Sqrt(variance);
        double zScore = std > 1e-9 ? (bestNcc - mean) / std : 0.0;

        return (bestIdx, subSampleIdx, bestNcc, zScore);
    }

    /// <summary>
    /// Precomputes the forward FFT and prefix energy sum of a search envelope so many query windows
    /// can be correlated across the entire track concurrently in parallel.
    /// </summary>
    public sealed class PreparedSearchEnvelope
    {
        private readonly int _searchLen;
        private readonly int _maxRefLen;
        private readonly int _fftLen;
        private readonly double[] _prefixSq;
        private readonly Complex[] _searchFft;

        public PreparedSearchEnvelope(ReadOnlySpan<double> search, int maxReferenceLength)
        {
            if (search.IsEmpty)
            {
                throw new ArgumentException("Search envelope must be non-empty.", nameof(search));
            }

            _searchLen = search.Length;
            _maxRefLen = Math.Max(1, maxReferenceLength);
            _fftLen = NextPowerOfTwo(_searchLen + _maxRefLen);

            _prefixSq = new double[_searchLen + 1];
            for (int i = 0; i < _searchLen; i++)
            {
                _prefixSq[i + 1] = _prefixSq[i] + (search[i] * search[i]);
            }

            _searchFft = new Complex[_fftLen];
            for (int i = 0; i < _searchLen; i++)
            {
                _searchFft[i] = new Complex(search[i], 0.0);
            }

            Transform(_searchFft, inverse: false);
        }

        public List<(int Index, double PeakNcc, double ZScore)> FindTopMatches(
            ReadOnlySpan<double> reference,
            int maxCandidates = 5,
            int minSeparationBins = 40)
        {
            if (reference.IsEmpty || reference.Length > _maxRefLen || _searchLen < reference.Length)
            {
                return [];
            }

            int m = reference.Length;
            int validCount = _searchLen - m + 1;

            double refEnergy = 0.0;
            for (int i = 0; i < m; i++)
            {
                refEnergy += reference[i] * reference[i];
            }

            if (refEnergy <= 1e-12)
            {
                return [];
            }

            var fb = new Complex[_fftLen];
            for (int i = 0; i < m; i++)
            {
                fb[i] = new Complex(reference[i], 0.0);
            }

            Transform(fb, inverse: false);

            var product = new Complex[_fftLen];
            for (int i = 0; i < _fftLen; i++)
            {
                product[i] = _searchFft[i] * Complex.Conjugate(fb[i]);
            }

            Transform(product, inverse: true);

            var nccValues = new double[validCount];
            double sum = 0.0;
            double sumSq = 0.0;

            for (int k = 0; k < validCount; k++)
            {
                double winEnergy = _prefixSq[k + m] - _prefixSq[k];
                double denom = Math.Sqrt(refEnergy * Math.Max(winEnergy, 1e-12));
                double ncc = denom > 1e-12 ? product[k].Real / denom : 0.0;
                nccValues[k] = ncc;
                sum += ncc;
                sumSq += ncc * ncc;
            }

            double mean = sum / validCount;
            double variance = Math.Max(0.0, (sumSq / validCount) - (mean * mean));
            double std = Math.Sqrt(variance);
            if (std <= 1e-9)
            {
                return [];
            }

            // Pick top local maxima separated by at least minSeparationBins
            var candidates = new List<(int Index, double Ncc)>(Math.Min(64, validCount));
            for (int k = 0; k < validCount; k++)
            {
                double v = nccValues[k];
                if (v <= mean + (2.0 * std) || v < 0.14)
                {
                    continue;
                }

                bool isPeak = (k == 0 || v >= nccValues[k - 1]) &&
                              (k == validCount - 1 || v >= nccValues[k + 1]);
                if (isPeak)
                {
                    candidates.Add((k, v));
                }
            }

            candidates.Sort((a, b) => b.Ncc.CompareTo(a.Ncc));

            var results = new List<(int Index, double PeakNcc, double ZScore)>(maxCandidates);
            foreach ((int idx, double ncc) in candidates)
            {
                if (results.Any(r => Math.Abs(r.Index - idx) < minSeparationBins))
                {
                    continue;
                }

                results.Add((idx, ncc, (ncc - mean) / std));
                if (results.Count >= maxCandidates)
                {
                    break;
                }
            }

            return results;
        }
    }
}
