using NAudio.Dsp;

namespace TwoSpeakers.Core;

/// <summary>
/// Measures how much later the second speaker plays than the first: each speaker gets its own chirp
/// (rising for the first, falling for the second, one second apart), the built-in microphone records,
/// and cross-correlation finds each chirp's arrival.
/// </summary>
public static class Calibration
{
    public const int Pairs = 5;
    public const double Period = 2.0;
    public const double Spacing = 1.0;
    public const double Lead = 0.5;
    public const double ChirpSeconds = 0.06;
    public const float Level = 0.8f;
    public static double Duration => Lead + Pairs * Period;

    /// <param name="OffsetMs">Positive: the second speaker plays this many milliseconds later.</param>
    /// <param name="SpreadMs">Largest deviation of a single pair from the mean.</param>
    public sealed record Result(double OffsetMs, double SpreadMs, int Pairs);

    public abstract record Outcome
    {
        public sealed record Measured(Result Result) : Outcome;

        /// <summary>The offset still moved during the measurement (Bluetooth settles for a while after a start).</summary>
        public sealed record Drifting : Outcome;

        public sealed record NotHeard : Outcome;
    }

    public static float[] Chirp(bool rising, double rate)
    {
        int n = (int)(ChirpSeconds * rate);
        var (f0, f1) = rising ? (300.0, 6000.0) : (6000.0, 300.0);
        double k = Math.Log(f1 / f0) / ChirpSeconds;
        var chirp = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = i / rate;
            double window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            chirp[i] = (float)(Math.Sin(2 * Math.PI * f0 * (Math.Exp(k * t) - 1) / k) * window);
        }
        return chirp;
    }

    public static (float[] First, float[] Second) Stimulus(double rate)
    {
        var first = new float[(int)(Duration * rate)];
        var second = new float[first.Length];
        float[] up = Chirp(true, rate), down = Chirp(false, rate);
        for (int i = 0; i < Pairs; i++)
        {
            int a = (int)((Lead + i * Period) * rate), b = (int)((Lead + i * Period + Spacing) * rate);
            for (int j = 0; j < up.Length; j++)
            {
                first[a + j] = Level * up[j];
                second[b + j] = Level * down[j];
            }
        }
        return (first, second);
    }

    public static Outcome Analyze(float[] recording, double rate)
    {
        float[] up = Correlate(recording, Chirp(true, rate));
        float[] down = Correlate(recording, Chirp(false, rate));

        // The playback start is not known exactly, so take the strongest rising chirps anywhere in the recording.
        // Their quality is measured against the untouched correlation: once more than half of the search copy
        // is cleared, its own median is zero.
        var search = (float[])up.Clone();
        float floor = Median(up);
        var starts = new List<double>();
        while (starts.Count < Pairs && Peak(search, 0, search.Length, rate, floor) is { Quality: > 8 } a)
        {
            starts.Add(a.Time);
            int lo = Math.Max(0, (int)((a.Time - Period * 0.75) * rate)), hi = Math.Min(search.Length, (int)((a.Time + Period * 0.75) * rate));
            Array.Clear(search, lo, Math.Max(0, hi - lo));
        }

        // Real chirps sit on the fixed playback grid; loud room noise does not.
        double grid = starts.Count == 0 ? 0 : starts.MaxBy(s => OnGrid(s, starts));
        var chirps = starts.Where(s => OnGrid(s, [grid]) == 1).Order();

        var offsets = new List<double>();
        foreach (double start in chirps)
        {
            if (Peak(up, (int)((start - 0.01) * rate), (int)((start + 0.01) * rate), rate) is not { } a) continue;
            if (Peak(down, (int)((a.Time + Spacing - 0.9) * rate), (int)((a.Time + Spacing + 0.9) * rate), rate) is not { Quality: > 8 } b) continue;
            offsets.Add((b.Time - a.Time - Spacing) * 1000);
        }
        if (offsets.Count < 3) return new Outcome.NotHeard();

        double mean = offsets.Average();
        double spread = offsets.Max(o => Math.Abs(o - mean));
        if (spread >= 1) return new Outcome.Drifting();
        return new Outcome.Measured(new Result(mean, spread, offsets.Count));
    }

    /// <summary>How many of <paramref name="times"/> lie on the playback grid through <paramref name="time"/> (multiples of the period, within 20 ms).</summary>
    private static int OnGrid(double time, IEnumerable<double> times) =>
        times.Count(other =>
        {
            double steps = Math.Round((other - time) / Period);
            return Math.Abs(other - time - steps * Period) < 0.02;
        });

    /// <summary>Magnitude of the cross-correlation of <paramref name="signal"/> with <paramref name="template"/>, computed via FFT.</summary>
    public static float[] Correlate(float[] signal, float[] template)
    {
        int log2n = (int)Math.Ceiling(Math.Log2(signal.Length + template.Length));
        int n = 1 << log2n;
        Complex[] s = Spectrum(signal, n, log2n), t = Spectrum(template, n, log2n);
        for (int k = 0; k < n; k++)
        {
            (float sr, float si, float tr, float ti) = (s[k].X, s[k].Y, t[k].X, t[k].Y);
            s[k].X = sr * tr + si * ti;
            s[k].Y = si * tr - sr * ti;
        }
        FastFourierTransform.FFT(false, log2n, s);
        var result = new float[Math.Max(0, signal.Length - template.Length)];
        for (int i = 0; i < result.Length; i++) result[i] = Math.Abs(s[i].X);
        return result;
    }

    private static Complex[] Spectrum(float[] x, int n, int log2n)
    {
        var data = new Complex[n];
        for (int i = 0; i < x.Length; i++) data[i].X = x[i];
        FastFourierTransform.FFT(true, log2n, data);
        return data;
    }

    /// <summary>Strongest peak in [lo, hi) with parabolic interpolation, plus its height over the window's median (or the given one).</summary>
    private static (double Time, float Quality)? Peak(float[] corr, int lo, int hi, double rate, float? median = null)
    {
        lo = Math.Max(1, lo);
        hi = Math.Min(corr.Length - 1, hi);
        if (hi - lo <= 2) return null;
        var window = corr.AsSpan(lo, hi - lo);
        int i = lo;
        for (int j = lo + 1; j < hi; j++)
            if (corr[j] > corr[i]) i = j;
        double a = corr[i - 1], b = corr[i], c = corr[i + 1];
        double shift = a - 2 * b + c == 0 ? 0 : 0.5 * (a - c) / (a - 2 * b + c);
        float floor = median ?? Median(window);
        return ((i + shift) / rate, floor > 0 ? corr[i] / floor : 0);
    }

    private static float Median(ReadOnlySpan<float> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }
}
