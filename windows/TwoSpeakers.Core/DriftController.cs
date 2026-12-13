namespace TwoSpeakers.Core;

/// <summary>
/// PipeWire's delay-locked loop (spa/utils/dll.h): turns the latency error of one speaker into a resampling
/// correction, so a speaker whose clock runs fast or slow stays locked to the capture clock instead of drifting
/// apart by several milliseconds per minute.
/// </summary>
public sealed class DriftController
{
    // PipeWire's widest bandwidth. Its ALSA driver narrows it once locked; in simulation that left half a
    // millisecond of slow creep for the sake of a smoother ratio, while the wide loop's ratio wobble of about
    // 150 ppm (a quarter of a cent) is far below what anyone can hear.
    private const double Bandwidth = 0.128;
    private const double MaxCorrection = 0.005;

    private readonly double w0, w1, w2, window;
    private double z1, z2, z3;

    /// <param name="period">Frames between two updates.</param>
    /// <param name="rate">Output sample rate.</param>
    public DriftController(double period, int rate)
    {
        double w = 2 * Math.PI * Bandwidth * period / rate;
        w0 = 1 - Math.Exp(-20 * w);
        w1 = w * 1.5 / period;
        w2 = w / 1.5;
        window = rate / period;
    }

    /// <summary>Factor for the output rate: below 1 consumes input faster.</summary>
    public double Correction { get; private set; } = 1;

    /// <summary>Running mean of the error in output frames, over about one second.</summary>
    public double MeanError { get; private set; }

    /// <param name="error">Latency minus its target, in output frames.</param>
    public void Update(double error)
    {
        z1 += w0 * (w1 * error - z1);
        z2 += w0 * (z1 - z2);
        z3 += w2 * z2;
        Correction = Math.Clamp(1 - (z2 + z3), 1 - MaxCorrection, 1 + MaxCorrection);
        MeanError += (error - MeanError) / window;
    }

    /// <summary>After a jump in the stream: forget the error, keep the rate estimate.</summary>
    public void Resync()
    {
        z1 = z2 = 0;
        z3 = 1 - Correction;
        MeanError = 0;
    }
}
