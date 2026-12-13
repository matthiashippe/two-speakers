using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ZweiBoxen.Core;

namespace ZweiBoxen;

/// <summary>Plays one speaker's feed through its own event-driven WASAPI stream on a real-time thread.</summary>
sealed class SpeakerOutput : IDisposable
{
    private readonly AudioClient client;
    private readonly AutoResetEvent ready = new(false);
    private readonly Thread thread;
    private readonly Action<Exception> failed;
    private readonly int channels, bufferFrames;
    private volatile bool running = true;
    private ulong frequency, firstPosition, firstTime, lastPosition, lastTime;

    public SpeakerOutput(AudioEndpoint speaker, int number, CaptureRing ring, Action<Exception> failed)
    {
        Speaker = speaker;
        Number = number;
        this.failed = failed;
        client = speaker.Device.CreateAudioClient();
        try
        {
            var mix = client.MixFormat;
            if (mix.SampleRate < 32000 || mix.Channels < 2)
            {
                Log.Write($"Box {number} in call mode: {mix}");
                throw new Problem($"Box {number} ist im Telefonmodus und klingt deshalb leise. Beende Programme wie Teams oder Zoom und schalte dann neu ein.");
            }
            channels = mix.Channels;
            client.Initialize(AudioClientShareMode.Shared,
                AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                30 * 10_000, 0, WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, channels), Guid.Empty);
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            bufferFrames = client.BufferSize;
            Log.Write($"Box {number}: \"{speaker.Name}\", {mix}, buffer {bufferFrames} frames, period {client.DefaultDevicePeriod / 10_000.0} ms, volume support {speaker.Device.AudioEndpointVolume.HardwareSupport}");
            Feed = new SpeakerFeed(ring, mix.SampleRate, client.DefaultDevicePeriod * mix.SampleRate / 1e7);
        }
        catch (COMException e)
        {
            client.Dispose();
            Log.Error($"Box {number}", e);
            throw new Problem($"Box {number} lässt sich nicht ansteuern. Schalte sie aus und wieder ein und drück dann auf „Einschalten“.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
        thread = new Thread(Run) { IsBackground = true, Name = $"Box {number}", Priority = ThreadPriority.Highest };
    }

    public AudioEndpoint Speaker { get; }
    public int Number { get; }
    public SpeakerFeed Feed { get; }

    /// <summary>Seconds the endpoint has actually played; stays at zero until audio really flows.</summary>
    public double PlayedSeconds => frequency == 0 ? 0 : (double)lastPosition / frequency;

    /// <summary>How fast the endpoint's clock runs against the PC clock, in parts per million.</summary>
    public double ClockPpm => lastTime == firstTime ? 0 : ((double)(lastPosition - firstPosition) / frequency / ((lastTime - firstTime) / 1e7) - 1) * 1e6;

    public void Start() => thread.Start();

    public void Dispose()
    {
        running = false;
        ready.Set();
        if (thread.IsAlive) thread.Join();
        client.Dispose();
        ready.Dispose();
    }

    private void Run()
    {
        int taskIndex = 0;
        nint mmcss = AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex);
        try
        {
            var render = client.AudioRenderClient;
            var clock = client.AudioClockClient;
            frequency = clock.Frequency;
            Fill(render);
            client.Start();
            while (running)
            {
                ready.WaitOne(200);
                if (!running) break;
                Fill(render);
                if (clock.GetPosition(out ulong position, out ulong time) && position > 0)
                {
                    if (firstTime == 0) (firstPosition, firstTime) = (position, time);
                    (lastPosition, lastTime) = (position, time);
                }
            }
            client.Stop();
        }
        catch (Exception e)
        {
            Log.Error($"Box {Number}", e);
            if (running) failed(new Problem($"Box {Number} hat die Verbindung verloren. Schalte sie aus und wieder ein und drück dann auf „Einschalten“."));
        }
        finally
        {
            if (mmcss != 0) AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    private void Fill(AudioRenderClient render)
    {
        int padding = client.CurrentPadding;
        int frames = bufferFrames - padding;
        if (frames == 0) return;
        long now = Router.Now();
        using var lease = render.GetBufferLease(frames, channels * sizeof(float));
        Feed.Render(MemoryMarshal.Cast<byte, float>(lease.Buffer), channels, now, padding);
        lease.Release(frames);
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    private static extern nint AvSetMmThreadCharacteristics(string taskName, ref int taskIndex);

    [DllImport("avrt.dll")]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);
}
