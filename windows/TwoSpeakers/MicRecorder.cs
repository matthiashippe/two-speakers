using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TwoSpeakers;

/// <summary>Records the PC's own microphone, mono at 48 kHz, for the calibration.</summary>
sealed class MicRecorder : IDisposable
{
    public const int SampleRate = 48000;
    public const int AccessDenied = unchecked((int)0x80070005);

    private readonly List<float> samples = [];
    private readonly WasapiRecorder recorder;

    public MicRecorder(MMDevice microphone)
    {
        try
        {
            recorder = Start(microphone, raw: true);
        }
        catch (Exception e) when (e is InvalidOperationException || e is COMException { HResult: not AccessDenied })
        {
            // Raw mode skips noise suppression, which can swallow the chirps, but not every microphone offers it.
            Log.Error("Microphone in raw mode", e);
            recorder = Start(microphone, raw: false);
        }
    }

    public int Count
    {
        get
        {
            lock (samples) return samples.Count;
        }
    }

    public float[] Samples(int from)
    {
        lock (samples) return from < samples.Count ? samples.GetRange(from, samples.Count - from).ToArray() : [];
    }

    /// <summary>A working microphone always picks up some noise; exactly zero means it is blocked or switched off.</summary>
    public float Peak()
    {
        lock (samples) return samples.Count == 0 ? 0 : samples.Max(Math.Abs);
    }

    public void Dispose() => recorder.Dispose();

    private WasapiRecorder Start(MMDevice microphone, bool raw)
    {
        var builder = new WasapiRecorderBuilder().WithDevice(microphone).WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1));
        var started = (raw ? builder.WithRawMode() : builder).Build();
        started.DataAvailable += OnData;
        started.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null) Log.Error("Microphone stopped", e.Exception);
        };
        try
        {
            started.StartRecording();
            return started;
        }
        catch
        {
            started.Dispose();
            throw;
        }
    }

    private void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long time)
    {
        var data = MemoryMarshal.Cast<byte, float>(buffer);
        lock (samples) samples.AddRange(data);
    }
}
