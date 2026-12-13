using TwoSpeakers.Core;

namespace TwoSpeakers.Core.Tests;

public class CalibrationTests
{
    private const int Rate = 48000;
    private const int Start = 17760;
    // As long as a real recording: the stimulus, its end awaited, then 1.5 s of Bluetooth latency.
    private const int Seconds = 12;

    [Theory]
    [InlineData(123.4567)]
    [InlineData(-251.3)]
    [InlineData(401.01)]
    public void MeasuresAFractionalOffsetFromAllPairs(double offsetMs)
    {
        var recording = Noise();
        float[] up = Calibration.Chirp(true, Rate), down = Calibration.Chirp(false, Rate);
        for (int i = 0; i < Calibration.Pairs; i++)
        {
            double a = Start + (Calibration.Lead + i * Calibration.Period) * Rate;
            Add(recording, up, a);
            Add(recording, down, a + (Calibration.Spacing + offsetMs / 1000) * Rate);
        }

        var measured = Assert.IsType<Calibration.Outcome.Measured>(Calibration.Analyze(recording, Rate));

        Assert.Equal(offsetMs, measured.Result.OffsetMs, 0.002);
        Assert.Equal(Calibration.Pairs, measured.Result.Pairs);
    }

    [Fact]
    public void MeasuresTheOffsetDespiteEchoAndAMissingPair()
    {
        const int offset = 5926;
        var recording = Noise();
        var (first, second) = Calibration.Stimulus(Rate);
        for (int i = 0; i < first.Length; i++)
        {
            bool missing = i >= (Calibration.Lead + 2 * Calibration.Period) * Rate && i < (Calibration.Lead + 3 * Calibration.Period) * Rate;
            if (missing) continue;
            foreach (var (at, gain) in new[] { (0, 0.2f), ((int)(0.009 * Rate), 0.06f) })
            {
                recording[Start + at + i] += gain * first[i];
                recording[Start + offset + at + i] += gain * second[i];
            }
        }

        var measured = Assert.IsType<Calibration.Outcome.Measured>(Calibration.Analyze(recording, Rate));

        Assert.Equal(offset * 1000.0 / Rate, measured.Result.OffsetMs, 0.01);
        Assert.Equal(4, measured.Result.Pairs);
    }

    [Fact]
    public void ReportsDriftingWhenTheOffsetMovesBetweenPairs()
    {
        var recording = Noise();
        float[] up = Calibration.Chirp(true, Rate), down = Calibration.Chirp(false, Rate);
        for (int i = 0; i < Calibration.Pairs; i++)
        {
            int a = Start + (int)((Calibration.Lead + i * Calibration.Period) * Rate);
            Add(recording, up, a);
            Add(recording, down, a + (int)(Calibration.Spacing * Rate) + 5000 + i * Rate / 1000);
        }

        Assert.IsType<Calibration.Outcome.Drifting>(Calibration.Analyze(recording, Rate));
    }

    [Fact]
    public void ReportsNotHeardWhenTheRecordingHasNoChirps()
    {
        Assert.IsType<Calibration.Outcome.NotHeard>(Calibration.Analyze(Noise(), Rate));
    }

    private static float[] Noise()
    {
        var random = new Random(7);
        var samples = new float[Seconds * Rate];
        for (int i = 0; i < samples.Length; i++) samples[i] = 0.02f * (float)(random.NextDouble() * 2 - 1);
        return samples;
    }

    /// <summary>Adds <paramref name="chirp"/> starting at a fractional sample position, by windowed-sinc interpolation.</summary>
    private static void Add(float[] recording, float[] chirp, double at)
    {
        const int taps = 32;
        for (int j = (int)at - taps; j <= (int)at + chirp.Length + taps; j++)
        {
            double x = j - at, sum = 0;
            for (int k = Math.Max(0, (int)Math.Ceiling(x - taps)); k <= Math.Min(chirp.Length - 1, (int)Math.Floor(x + taps)); k++)
            {
                double d = x - k;
                double sinc = d == 0 ? 1 : Math.Sin(Math.PI * d) / (Math.PI * d);
                sum += chirp[k] * sinc * (0.5 + 0.5 * Math.Cos(Math.PI * d / taps));
            }
            recording[j] += 0.2f * (float)sum;
        }
    }
}
