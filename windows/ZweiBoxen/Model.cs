using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using ZweiBoxen.Core;

namespace ZweiBoxen;

enum Phase { Off, Starting, Calibrating, Synced, Failed }

/// <param name="CanPlay">A click plays a short sound on this box.</param>
sealed record SpeakerCard(int Number, string? Name, bool CanPlay)
{
    public string Title => $"Box {Number}";
    public string Detail => Name ?? "nicht verbunden";
    public bool IsConnected => Name != null;
}

sealed class Model : INotifyPropertyChanged
{
    private const string MicrophoneBlocked = "Zwei Boxen hört über das Mikrofon nichts. Erlaube in den Einstellungen, dass Desktop-Apps das Mikrofon benutzen dürfen, und gleiche dann neu ab.";
    private const string AppVolumeSettings = "ms-settings:apps-volume";
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    private readonly MMDeviceEnumerator enumerator = new();
    private readonly MMDeviceNotificationClient deviceChanges;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer statsTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private List<AudioEndpoint> speakers = [];
    private Router? router;
    private AudioTakeover? takeover;
    private CancellationTokenSource? session;
    private Phase phase;
    private Calibration.Result? result;
    private Problem? problem;
    private double measuredMs, fineTuneMs, volume = 0.5;
    private bool resumeWhenBack;

    public Model()
    {
        AudioTakeover.RestoreAfterCrash(enumerator);
        Devices.LogAll(enumerator);
        deviceChanges = enumerator.CreateNotificationClient();
        deviceChanges.DeviceStateChanged += (_, _) => RefreshSpeakers();
        deviceChanges.DeviceAdded += (_, _) => RefreshSpeakers();
        deviceChanges.DeviceRemoved += (_, _) => RefreshSpeakers();
        statsTimer.Tick += (_, _) => LogStats();
        RefreshSpeakers();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<SpeakerCard> Cards => [Card(1), Card(2)];
    public bool HasPair => speakers.Count >= 2;
    public bool NeedsSpeakers => !HasPair;
    public bool IsOn => takeover != null;
    public string PowerText => IsOn ? "Ausschalten" : "Einschalten";
    public bool IsBusy => phase is Phase.Starting or Phase.Calibrating;
    public string BusyText => phase == Phase.Starting ? "Starte …" : "Gleiche die Boxen ab. Bitte kurz leise sein.";
    public bool IsSynced => phase == Phase.Synced;
    public string SyncedText => result is { } r
        ? $"Box {(r.OffsetMs >= 0 ? 2 : 1)} war {Math.Abs(r.OffsetMs).ToString("0.0", German)} ms später. Box {(r.OffsetMs >= 0 ? 1 : 2)} wartet jetzt genau so lange."
        : "";
    public bool IsFailed => phase == Phase.Failed;
    public string FailureText => problem?.Message ?? "";
    public string? SettingsLink => IsFailed ? problem?.SettingsLink : null;
    public bool HasSettingsLink => SettingsLink != null;
    public bool CanCalibrate => router != null && !IsBusy;

    private SpeakerCard Card(int number) => new(number, speakers.ElementAtOrDefault(number - 1)?.Name, CanCalibrate);

    /// <summary>Manual correction added to the measured offset in milliseconds.</summary>
    public double FineTuneMs
    {
        get => fineTuneMs;
        set
        {
            fineTuneMs = value;
            ApplyDelays();
            Changed();
        }
    }

    public string FineTuneText => (fineTuneMs >= 0 ? "+" : "") + fineTuneMs.ToString("0.0", German) + " ms";

    public double Volume
    {
        get => volume;
        set
        {
            if (Math.Abs(value - volume) < 0.001) return;
            volume = value;
            takeover?.SetVolume((float)value);
            Changed();
        }
    }

    public async Task TurnOn()
    {
        if (!HasPair || IsOn) return;
        var pair = speakers.Take(2).ToList();
        var cancel = new CancellationTokenSource();
        session = cancel;
        problem = null;
        SetPhase(Phase.Starting);
        try
        {
            var sink = Devices.Sink(enumerator) ?? throw new Problem(
                "Zwei Boxen braucht einen Tonausgang im PC, zum Beispiel die eingebauten Lautsprecher. Steck Kopfhörer in die Kopfhörerbuchse und schalte dann ein.");
            takeover = new AudioTakeover(enumerator, sink, Devices.Microphone(enumerator), pair);
            takeover.VolumeKeysChanged += level => Volume = level;
            takeover.SinkLost += () => Fail(new Problem("Der Tonausgang im PC ist nicht mehr da. Drück noch mal auf „Einschalten“."));
            takeover.SetVolume((float)volume);
            Changed();
            var started = await Router.StartAsync(pair, e => dispatcher.BeginInvoke(() =>
            {
                if (!cancel.IsCancellationRequested) Fail(e);
            }));
            if (cancel.IsCancellationRequested)
            {
                started.Dispose();
                return;
            }
            router = started;
        }
        catch (Exception e)
        {
            if (!cancel.IsCancellationRequested) Fail(e);
            return;
        }
        ApplyDelays();
        statsTimer.Start();
        await Calibrate();
    }

    public void TurnOff()
    {
        resumeWhenBack = false;
        Stop();
        SetPhase(Phase.Off);
    }

    /// <summary>Stops everything after an error and shows it.</summary>
    public void Fail(Exception e)
    {
        Log.Error("Failed", e);
        Stop();
        Show(e as Problem ?? new Problem("Etwas hat nicht geklappt. Schalte bitte neu ein."));
    }

    public async Task Calibrate()
    {
        if (router is not { } r || takeover is not { } t || session is not { } s) return;
        var token = s.Token;
        Calibration.Outcome outcome;
        try
        {
            outcome = await Measure(r, t, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Problem p)
        {
            Log.Write($"Calibration: {p.Message}");
            Show(p);
            return;
        }
        catch (Exception e)
        {
            Fail(e);
            return;
        }

        switch (outcome)
        {
            case Calibration.Outcome.Measured measured:
                measuredMs = measured.Result.OffsetMs;
                result = measured.Result;
                fineTuneMs = 0;
                ApplyDelays();
                SetPhase(Phase.Synced);
                WarnAboutDirectPlayers();
                break;
            case Calibration.Outcome.Drifting:
                Show(new Problem("Die Boxen laufen noch auseinander. Warte eine Minute und gleich dann neu ab."));
                break;
            default:
                Show(new Problem("Das Mikrofon hat nicht beide Boxen gehört. Stell sie näher an den PC oder dreh lauter und gleich neu ab."));
                break;
        }
    }

    /// <summary>Plays a short sound on one box only, so two boxes with the same name can be told apart.</summary>
    public void Identify(int number) => router?.Identify(number);

    private async Task<Calibration.Outcome> Measure(Router r, AudioTakeover t, CancellationToken token)
    {
        const int attempts = 4;
        var microphone = Devices.Microphone(enumerator)
            ?? throw new Problem("Kein Mikrofon gefunden. Schließ ein Mikrofon oder eine Webcam an und gleiche dann neu ab.");
        SetPhase(Phase.Calibrating);
        for (int i = 0; !r.IsFlowing; i++)
        {
            if (i == 100)
            {
                var silent = r.SilentSpeakers.ToList();
                throw new Problem(silent.Count == 1
                    ? $"Box {silent[0]} nimmt keinen Ton an. Schalte sie aus und wieder ein."
                    : "Die Boxen nehmen keinen Ton an. Schalte sie aus und wieder ein.");
            }
            await Task.Delay(200, token);
        }

        try
        {
            t.OpenMicrophone(microphone);
            // Measure at a fixed level so a quietly set volume doesn't hide the chirps from the microphone.
            t.SetSpeakerVolume((float)Math.Max(volume, 0.85));
            using var recorder = StartMicrophone(microphone);
            // Starting the microphone briefly stalls the Bluetooth output, and the offset moves for a few seconds afterwards.
            await Task.Delay(4000, token);
            if (recorder.Peak() == 0) throw new Problem(MicrophoneBlocked, "ms-settings:privacy-microphone");

            Calibration.Outcome outcome = new Calibration.Outcome.NotHeard();
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                int mark = recorder.Count;
                var (first, second) = Calibration.Stimulus(Router.CaptureRate);
                r.PlayChirps(first, second);
                await Task.Delay(TimeSpan.FromSeconds(Calibration.Duration), token);
                for (int i = 0; i < 100 && r.IsPlayingChirps; i++) await Task.Delay(200, token);
                // The last chirp still travels through the Bluetooth latency.
                await Task.Delay(1500, token);
                var recording = recorder.Samples(mark);
                outcome = await Task.Run(() => Calibration.Analyze(recording, MicRecorder.SampleRate), token);
                Log.Write($"Calibration attempt {attempt}: {outcome}");
                if (outcome is Calibration.Outcome.Measured || attempt == attempts) break;
                await Task.Delay(3000, token);
            }
            return outcome;
        }
        finally
        {
            t.SetSpeakerVolume((float)volume);
            t.CloseMicrophone(microphone);
        }
    }

    private static MicRecorder StartMicrophone(AudioEndpoint microphone)
    {
        try
        {
            return new MicRecorder(microphone.Device);
        }
        catch (COMException e)
        {
            Log.Error("Microphone", e);
            throw e.HResult == MicRecorder.AccessDenied
                ? new Problem(MicrophoneBlocked, "ms-settings:privacy-microphone")
                : new Problem("Das Mikrofon lässt sich nicht starten.");
        }
    }

    private void RefreshSpeakers()
    {
        var found = Devices.Speakers(enumerator);
        if (found.Select(s => s.Id).SequenceEqual(speakers.Select(s => s.Id))) return;
        Log.Write("Speakers: " + string.Join(", ", found.Select(s => $"\"{s.Name}\" {s.Id}")));
        bool pairGone = IsOn && !found.Take(2).Select(s => s.Id).SequenceEqual(speakers.Take(2).Select(s => s.Id));
        speakers = found;
        if (pairGone)
        {
            TurnOff();
            // A Bluetooth dropout or a box switched off by mistake: carry on once it is back.
            resumeWhenBack = true;
        }
        if (HasPair && !IsOn) volume = speakers[0].Device.AudioEndpointVolume.MasterVolumeLevelScalar;
        Changed();
        if (resumeWhenBack && HasPair && !IsOn)
        {
            resumeWhenBack = false;
            _ = TurnOn();
        }
    }

    private void LogStats()
    {
        if (router == null) return;
        Log.Write(router.Describe());
        WarnAboutDirectPlayers();
    }

    /// <summary>Shows an app that plays straight to a box, and clears the hint once it no longer does.</summary>
    private void WarnAboutDirectPlayers()
    {
        if (router == null || IsBusy) return;
        List<(int Speaker, string App)> direct;
        try
        {
            direct = router.DirectPlayers();
        }
        catch (COMException e)
        {
            Log.Error("Sessions", e);
            return;
        }
        if (direct.Count > 0 && phase != Phase.Failed)
        {
            var (speaker, app) = direct[0];
            Log.Write($"{app} plays on box {speaker} directly");
            Show(new Problem($"{app} spielt direkt auf Box {speaker}. Stell in {app} die Tonausgabe auf „Standard“.", AppVolumeSettings));
        }
        else if (direct.Count == 0 && phase == Phase.Failed && problem?.SettingsLink == AppVolumeSettings)
        {
            SetPhase(Phase.Synced);
        }
    }

    private void Stop()
    {
        session?.Cancel();
        session = null;
        statsTimer.Stop();
        router?.Dispose();
        router = null;
        takeover?.Dispose();
        takeover = null;
    }

    private void Show(Problem p)
    {
        problem = p;
        SetPhase(Phase.Failed);
    }

    private void ApplyDelays()
    {
        double total = measuredMs + fineTuneMs;
        router?.SetDelays(Math.Max(total, 0), Math.Max(-total, 0));
    }

    private void SetPhase(Phase value)
    {
        phase = value;
        Log.Write($"Phase {value}");
        Changed();
    }

    // An empty name refreshes every binding; the window is small enough that this costs nothing.
    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}
