using TwoSpeakers.Core;

namespace TwoSpeakers.Core.Tests;

public class SpeakerFeedTests
{
    [Fact]
    public void KeepsTheOffsetBetweenSpeakersWhoseClocksDrift()
    {
        var simulation = new Simulation(captureClockError: 50e-6, clicks: true);
        var fast = simulation.AddSpeaker(44100, clockError: 1500e-6, delay: 0.2);
        var slow = simulation.AddSpeaker(48000, clockError: -300e-6, delay: 0);

        simulation.Run(60);

        var offsets = fast.ClickLatencies(after: 10).Join(slow.ClickLatencies(after: 10), a => a.Click, b => b.Click, (a, b) => a.Latency - b.Latency).ToList();
        Assert.True(offsets.Count > 40);
        Assert.All(offsets, offset => Assert.Equal(0.2, offset, 0.0003));
    }

    [Fact]
    public void KeepsTheLatencyWhenTheCapturePauses()
    {
        var simulation = new Simulation(captureClockError: 50e-6, clicks: true) { Pause = (30, 33) };
        var speaker = simulation.AddSpeaker(44100, clockError: 1500e-6, delay: 0.1);

        simulation.Run(50);

        var latencies = speaker.ClickLatencies(after: 20).Select(c => c.Latency).ToList();
        Assert.True(latencies.Count > 20);
        Assert.True(latencies.Max() - latencies.Min() < 0.0003, $"latency moved by {(latencies.Max() - latencies.Min()) * 1000:0.000} ms");
    }

    [Fact]
    public void PlaysChirpsWithoutTheSpeakerDelay()
    {
        var simulation = new Simulation(captureClockError: 0, clicks: false);
        var delayed = simulation.AddSpeaker(44100, clockError: 1500e-6, delay: 0.25);
        var other = simulation.AddSpeaker(48000, clockError: 0, delay: 0);
        simulation.Run(10);

        long start = (long)simulation.Ring.Position(Simulation.Ticks(simulation.Time));
        delayed.Feed.PlayChirps([1f], start);
        other.Feed.PlayChirps([1f], start);
        simulation.Run(2);

        Assert.Equal(delayed.ClickTimes().Single(), other.ClickTimes().Single(), 0.0005);
        Assert.False(delayed.Feed.IsPlayingChirps);
    }

    /// <summary>
    /// Capture packets of 10 ms with jittered timestamps, and endpoints that each take one 10 ms period per engine
    /// pass from a 30 ms buffer on their own clock; the render callback refills the buffer shortly after each pass.
    /// </summary>
    private sealed class Simulation(double captureClockError, bool clicks)
    {
        public const int CaptureRate = 48000;
        private const int Packet = 480;
        private readonly Random random = new(3);
        private readonly List<Speaker> speakers = [];
        private long packet;

        public CaptureRing Ring { get; } = new(CaptureRate, 0);
        public double Time { get; private set; }
        public (double From, double To) Pause { get; init; }

        public static long Ticks(double seconds) => (long)Math.Round(seconds * 1e7);

        public Speaker AddSpeaker(int rate, double clockError, double delay)
        {
            var speaker = new Speaker(this, rate, clockError, delay);
            speakers.Add(speaker);
            return speaker;
        }

        public void Run(double seconds)
        {
            double end = Time + seconds;
            while (true)
            {
                double capture = CaptureTime((packet + 1) * Packet);
                var speaker = speakers.MinBy(s => s.NextCallback)!;
                Time = Math.Min(capture, speaker.NextCallback);
                if (Time > end) break;
                if (capture <= speaker.NextCallback) Deliver();
                else speaker.Callback(Jitter(0.001) + 0.0005);
            }
            Time = end;
        }

        public double CaptureTime(long frame) => frame / (CaptureRate * (1 + captureClockError));

        private void Deliver()
        {
            long first = packet++ * Packet;
            double start = CaptureTime(first);
            if (start >= Pause.From && start < Pause.To) return;
            var data = new float[Packet * 2];
            for (int f = 0; f < Packet; f++)
                if (clicks && (first + f) % CaptureRate == 0) data[2 * f] = data[2 * f + 1] = 1;
            Ring.Write(data, Ticks(start + Jitter(0.0005)));
        }

        private double Jitter(double range) => (random.NextDouble() - 0.5) * range;

        public sealed class Speaker
        {
            private readonly Simulation simulation;
            private readonly int rate, period;
            private readonly double clock, delay;
            private readonly List<float> output = [];
            private long written;
            private int pass;

            public Speaker(Simulation simulation, int rate, double clockError, double delay)
            {
                this.simulation = simulation;
                this.rate = rate;
                this.delay = delay;
                period = rate / 100;
                clock = rate * (1 + clockError);
                Feed = new SpeakerFeed(simulation.Ring, rate, period) { Delay = delay };
            }

            public SpeakerFeed Feed { get; }
            public double NextCallback { get; private set; }

            public void Callback(double nextWakeUp)
            {
                int padding = (int)(written - (long)pass * period);
                Assert.True(padding >= 0, "endpoint buffer ran empty");
                var block = new float[3 * period - padding];
                Feed.Render(block, 1, Ticks(simulation.Time), padding);
                output.AddRange(block);
                written += block.Length;
                pass++;
                NextCallback = pass * period / clock + nextWakeUp;
            }

            /// <summary>Pass k takes frames [(k - 1) * period, k * period) at its own clock.</summary>
            private double PlayTime(long frame) => (frame / period + 1) * period / clock + frame % period / clock;

            public List<double> ClickTimes()
            {
                var times = new List<double>();
                for (int i = 0; i < output.Count; i++)
                {
                    if (output[i] < 0.3f) continue;
                    int peak = i;
                    for (int j = i; j < Math.Min(output.Count, i + 64); j++)
                        if (output[j] > output[peak]) peak = j;
                    times.Add(PlayTime(peak));
                    i += rate / 10;
                }
                return times;
            }

            public IEnumerable<(long Click, double Latency)> ClickLatencies(double after) =>
                from time in ClickTimes()
                let click = (long)Math.Round(time - SpeakerFeed.Lead - delay - 0.01)
                let captured = simulation.CaptureTime(click * CaptureRate)
                where captured > after
                select (click, time - captured);
        }
    }
}
