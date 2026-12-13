using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using ZweiBoxen.Core;

namespace ZweiBoxen;

/// <summary>
/// Captures all system audio except this app's own output (so the speakers' streams and chirps never feed back)
/// and plays it on two speakers, each locked to the capture clock with its own delay.
/// </summary>
sealed class Router : IDisposable
{
    public const int CaptureRate = 48000;
    private const string CaptureFailed = "Der Ton vom PC lässt sich nicht abgreifen. Starte den PC neu und schalte dann wieder ein.";

    private readonly WasapiRecorder capture;
    private readonly CaptureRing ring;
    private readonly SpeakerOutput[] outputs;
    private float capturePeak;

    private Router(WasapiRecorder capture, CaptureRing ring, SpeakerOutput[] outputs)
    {
        this.capture = capture;
        this.ring = ring;
        this.outputs = outputs;
    }

    /// <summary>QueryPerformanceCounter time in the 100 ns units WASAPI uses for its timestamps.</summary>
    public static long Now() => (long)(Stopwatch.GetTimestamp() * (1e7 / Stopwatch.Frequency));

    /// <param name="failed">Called on an audio thread when playback breaks off.</param>
    public static async Task<Router> StartAsync(IReadOnlyList<AudioEndpoint> speakers, Action<Exception> failed)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new Problem("Dein Windows ist zu alt für Zwei Boxen. Installiere die neuesten Updates und starte den PC dann neu.");
        var builder = new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)Environment.ProcessId, ProcessLoopbackMode.ExcludeTargetProcessTree)
            // The process-loopback device has no mix format of its own.
            .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(CaptureRate, 2))
            .WithMmcssThreadPriority();
        WasapiRecorder capture;
        try
        {
            capture = await Task.Run(builder.BuildAsync);
        }
        catch (Exception e)
        {
            Log.Error($"Process loopback on Windows {Environment.OSVersion.Version}", e);
            throw new Problem(CaptureFailed);
        }

        var ring = new CaptureRing(CaptureRate, Now());
        var outputs = new List<SpeakerOutput>();
        try
        {
            for (int i = 0; i < speakers.Count; i++) outputs.Add(new SpeakerOutput(speakers[i], i + 1, ring, failed));
        }
        catch
        {
            outputs.ForEach(o => o.Dispose());
            capture.Dispose();
            throw;
        }

        var router = new Router(capture, ring, [.. outputs]);
        capture.DataAvailable += router.OnCaptured;
        capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception == null) return;
            Log.Error("Capture", e.Exception);
            failed(new Problem("Der Ton vom PC kommt nicht mehr an. Schalte neu ein."));
        };
        try
        {
            await Task.Run(capture.StartRecording);
        }
        catch (COMException e)
        {
            router.Dispose();
            Log.Error("Capture start", e);
            throw new Problem(CaptureFailed);
        }
        foreach (var output in outputs) output.Start();
        return router;
    }

    /// <summary>Both speakers have played for a second and their latency has settled.</summary>
    public bool IsFlowing => outputs.All(o => o.PlayedSeconds >= 1 && o.Feed.IsSettled);

    public IEnumerable<int> SilentSpeakers => outputs.Where(o => o.PlayedSeconds < 1).Select(o => o.Number);

    public bool IsPlayingChirps => outputs.Any(o => o.Feed.IsPlayingChirps);

    /// <summary>Delays in milliseconds for the first and second speaker.</summary>
    public void SetDelays(double first, double second)
    {
        outputs[0].Feed.Delay = first / 1000;
        outputs[1].Feed.Delay = second / 1000;
    }

    /// <summary>Plays one mono signal per speaker instead of the system audio, then returns to normal playback.</summary>
    public void PlayChirps(float[] first, float[] second)
    {
        long start = (long)Math.Ceiling(ring.Position(Now()));
        outputs[0].Feed.PlayChirps(first, start);
        outputs[1].Feed.PlayChirps(second, start);
    }

    /// <summary>Plays three short chirps on one speaker only, so the user can tell which box is which.</summary>
    public void Identify(int number)
    {
        var chirp = Calibration.Chirp(true, CaptureRate);
        var signal = new float[CaptureRate / 2];
        for (int k = 0; k < 3; k++)
            for (int i = 0; i < chirp.Length; i++) signal[k * CaptureRate / 6 + i] = Calibration.Level * chirp[i];
        outputs[number - 1].Feed.PlayChirps(signal, (long)Math.Ceiling(ring.Position(Now())));
    }

    /// <summary>One log line with the capture level and each speaker's clock and control state.</summary>
    public string Describe()
    {
        var line = $"capture peak {Interlocked.Exchange(ref capturePeak, 0).ToString("0.000", CultureInfo.InvariantCulture)}";
        foreach (var o in outputs)
            line += FormattableString.Invariant($"; box {o.Number}: clock {o.ClockPpm:+0;-0} ppm, correction {(o.Feed.Correction - 1) * 1e6:+0;-0} ppm, error {o.Feed.MeanErrorMs:0.00} ms, resyncs {o.Feed.Resyncs}");
        return line;
    }

    /// <summary>
    /// Apps that play straight to a speaker (an output chosen in the app or in the Windows volume mixer): process
    /// loopback captures them too, so they sound undelayed on that box next to the copy Zwei Boxen plays.
    /// </summary>
    public List<(int Speaker, string App)> DirectPlayers()
    {
        var found = new List<(int, string)>();
        foreach (var o in outputs)
        {
            var manager = o.Speaker.Device.AudioSessionManager;
            manager.RefreshSessions();
            for (int i = 0; i < manager.Sessions.Count; i++)
            {
                var session = manager.Sessions[i];
                if (session.State == AudioSessionState.AudioSessionStateActive && session.GetProcessID != Environment.ProcessId
                    && AppName(session.GetProcessID) is { } app)
                    found.Add((o.Number, app));
            }
        }
        return found;
    }

    private static string? AppName(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            // The description is the name people know ("Microsoft Edge", not "msedge"), but protected processes hide it.
            try
            {
                return process.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } name ? name : process.ProcessName;
            }
            catch (Win32Exception)
            {
                return process.ProcessName;
            }
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        foreach (var output in outputs) output.Dispose();
        capture.Dispose();
    }

    private void OnCaptured(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long time)
    {
        var stereo = MemoryMarshal.Cast<byte, float>(buffer);
        bool timed = time > 0 && (flags & AudioClientBufferFlags.TimestampError) == 0;
        ring.Write(stereo, timed ? time : Now());
        float peak = capturePeak;
        foreach (float sample in stereo) peak = Math.Max(peak, Math.Abs(sample));
        capturePeak = peak;
    }
}
