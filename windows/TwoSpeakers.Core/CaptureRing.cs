namespace TwoSpeakers.Core;

/// <summary>
/// The captured system audio as one stereo timeline that both speaker feeds read from. One writer, any number
/// of readers. <see cref="Position"/> maps wall-clock time onto the timeline, so it keeps advancing while
/// the capture delivers nothing: process loopback sends no packets at all while no app plays.
/// </summary>
/// <remarks>Times are QueryPerformanceCounter values in 100 ns units, as WASAPI reports them.</remarks>
public sealed class CaptureRing
{
    private const double GapSeconds = 0.02;

    private readonly float[] samples;
    private readonly int capacity;
    private long written;
    private double origin;

    public CaptureRing(int sampleRate, long now, double seconds = 3)
    {
        SampleRate = sampleRate;
        capacity = (int)(sampleRate * seconds);
        samples = new float[capacity * 2];
        origin = now;
    }

    public int SampleRate { get; }

    /// <summary>The timeline position that is being captured right now.</summary>
    public double Position(long now) => (now - Volatile.Read(ref origin)) * SampleRate / 1e7;

    /// <param name="time">When the first frame was captured.</param>
    public void Write(ReadOnlySpan<float> stereo, long time)
    {
        long position = written;
        long expected = (long)Math.Round(Position(time));
        if (expected - position > GapSeconds * SampleRate)
        {
            for (long p = Math.Max(position, expected - capacity); p < expected; p++) samples[Slot(p)] = samples[Slot(p) + 1] = 0;
            position = expected;
        }

        int frames = stereo.Length / 2;
        for (int f = 0; f < frames; f++)
        {
            int slot = Slot(position + f);
            samples[slot] = stereo[2 * f];
            samples[slot + 1] = stereo[2 * f + 1];
        }
        // Timestamps jitter by a fraction of a millisecond; averaging over about a second keeps that noise
        // out of the speakers' latency control while still following the capture clock.
        double anchor = time - position * 1e7 / SampleRate;
        Volatile.Write(ref origin, written == 0 ? anchor : origin + (anchor - origin) / 100);
        Volatile.Write(ref written, position + frames);
    }

    /// <summary>Copies stereo frames starting at <paramref name="position"/>; anything not captured (yet) is silence.</summary>
    public void Read(long position, Span<float> stereo)
    {
        long end = Volatile.Read(ref written);
        long start = Math.Max(0, end - capacity);
        for (int f = 0; f < stereo.Length / 2; f++)
        {
            long p = position + f;
            bool captured = p >= start && p < end;
            stereo[2 * f] = captured ? samples[Slot(p)] : 0;
            stereo[2 * f + 1] = captured ? samples[Slot(p) + 1] : 0;
        }
    }

    private int Slot(long position) => (int)(position % capacity) * 2;
}
