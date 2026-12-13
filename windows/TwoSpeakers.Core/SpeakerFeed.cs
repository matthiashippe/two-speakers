using NAudio.Dsp;

namespace TwoSpeakers.Core;

/// <summary>
/// Turns the capture timeline into one speaker's output: delays it, resamples it to the speaker's rate, keeps the
/// speaker's latency locked to the capture clock, adds the keep-awake tone and plays calibration chirps.
/// <see cref="Render"/> runs on the speaker's audio thread; everything else may be called from any thread.
/// </summary>
public sealed class SpeakerFeed
{
    /// <summary>
    /// Seconds between capture and playback on top of the speaker's delay. Covers 10 ms capture packets, a 30 ms
    /// endpoint buffer and thread wake-up jitter; Bluetooth itself adds far more.
    /// </summary>
    public const double Lead = 0.08;
    private const double MaxError = 0.02;
    private const double FadeSeconds = 0.005;
    private const double SettleSeconds = 2;

    private readonly CaptureRing ring;
    private readonly int rate;
    private readonly WdlResampler resampler = new();
    private readonly DriftController controller;
    private readonly KeepAwakeTone keepAwake;
    private float[] stereo = [];
    private long next;
    private long rendered, renderedAtJump;
    private float gain;
    private bool jumpPending = true;
    private int resyncRequested;
    private double delay;
    private Chirps? chirps;

    private sealed record Chirps(float[] Samples, long Start);

    /// <param name="periodFrames">Frames the endpoint takes per engine pass, i.e. between two <see cref="Render"/> calls.</param>
    public SpeakerFeed(CaptureRing ring, int sampleRate, double periodFrames)
    {
        this.ring = ring;
        rate = sampleRate;
        controller = new DriftController(periodFrames, sampleRate);
        keepAwake = new KeepAwakeTone(sampleRate);
        // Sinc, not the default cubic interpolation: at ratios near 1 a cubic interpolator causes a slow, audible flutter.
        resampler.SetMode(false, 0, true, 64, 32);
        resampler.SetFeedMode(false);
    }

    /// <summary>Seconds this speaker plays later than the timeline. A change is applied at once with a short fade.</summary>
    public double Delay
    {
        get => Volatile.Read(ref delay);
        set
        {
            if (value == Delay) return;
            Volatile.Write(ref delay, value);
            Volatile.Write(ref resyncRequested, 1);
        }
    }

    public double Correction => controller.Correction;
    public double MeanErrorMs => controller.MeanError / rate * 1000;
    public int Resyncs { get; private set; }
    public bool IsSettled => rendered - renderedAtJump > SettleSeconds * rate && Math.Abs(MeanErrorMs) < 0.5;
    public bool IsPlayingChirps => Volatile.Read(ref chirps) != null;

    /// <summary>
    /// Plays <paramref name="signal"/> instead of the system audio from timeline position <paramref name="start"/>.
    /// The speaker's delay is left out, so the chirps of both speakers show their raw offset.
    /// </summary>
    public void PlayChirps(float[] signal, long start) =>
        Volatile.Write(ref chirps, new Chirps(signal, start - (long)Math.Round(Delay * ring.SampleRate)));

    /// <param name="now">QueryPerformanceCounter time in 100 ns units.</param>
    /// <param name="padding">Frames still queued in the endpoint buffer; they play before this block.</param>
    public void Render(Span<float> output, int channels, long now, int padding)
    {
        int frames = output.Length / channels;
        // Read the request before the delay: the setter writes them the other way round.
        bool requested = Interlocked.Exchange(ref resyncRequested, 0) == 1;
        double target = Delay + Lead - (double)padding / rate;
        double timeline = ring.Position(now);
        double queued = (timeline - next) / ring.SampleRate + resampler.GetCurrentLatency();
        double error = queued - target;

        if (requested || Math.Abs(error) > MaxError) jumpPending = true;
        if (jumpPending && gain == 0)
        {
            next = (long)Math.Round(timeline - target * ring.SampleRate);
            resampler.Reset();
            controller.Resync();
            jumpPending = false;
            renderedAtJump = rendered;
            Resyncs++;
        }
        else if (!jumpPending)
        {
            controller.Update(error * rate);
        }

        resampler.SetRates(ring.SampleRate, rate * controller.Correction);
        if (stereo.Length < frames * 2) stereo = new float[frames * 2];
        int needed = resampler.ResamplePrepare(frames, 2, out var input);
        Fill(input[..(needed * 2)]);
        int produced = resampler.ResampleOut(stereo, needed, frames, 2);

        float step = (float)(1 / (FadeSeconds * rate)), goal = jumpPending ? 0 : 1;
        for (int f = 0; f < frames; f++)
        {
            gain = goal > gain ? Math.Min(goal, gain + step) : Math.Max(goal, gain - step);
            float left = f < produced ? stereo[2 * f] * gain : 0;
            float right = f < produced ? stereo[2 * f + 1] * gain : 0;
            float tone = keepAwake.Value(rendered + f);
            for (int c = 0; c < channels; c++)
                output[f * channels + c] = (channels == 1 ? (left + right) / 2 : c == 0 ? left : c == 1 ? right : 0) + tone;
        }
        rendered += frames;
    }

    private void Fill(Span<float> input)
    {
        int frames = input.Length / 2;
        ring.Read(next, input);
        if (Volatile.Read(ref chirps) is { } c)
        {
            for (int f = 0; f < frames; f++)
            {
                long i = next + f - c.Start;
                if (i >= 0 && i < c.Samples.Length) input[2 * f] = input[2 * f + 1] = c.Samples[i];
            }
            if (next + frames >= c.Start + c.Samples.Length) Interlocked.CompareExchange(ref chirps, null, c);
        }
        next += frames;
    }
}
