using System.IO;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace ZweiBoxen;

/// <summary>
/// Keeps the original sound from playing undelayed while Zwei Boxen runs: other apps play to the default output,
/// which becomes a muted endpoint inside the PC, while process loopback still captures them at full level.
/// Everything it changes is saved to disk first, so a crash is undone at the next start.
/// </summary>
sealed class AudioTakeover : IDisposable
{
    private static readonly string SavedPath = Path.Combine(Log.Folder, "restore.json");
    private static readonly Role[] Roles = [Role.Console, Role.Multimedia, Role.Communications];

    private readonly MMDeviceEnumerator enumerator;
    private readonly AudioEndpoint sink;
    private readonly IReadOnlyList<AudioEndpoint> speakers;
    private readonly List<Default> wanted = [];
    private readonly Saved saved;
    private readonly MMDeviceNotificationClient? notifications;
    private readonly VolumeKeys? volumeKeys;
    private bool disposed;

    private sealed record Default(DataFlow Flow, Role Role, string DeviceId);
    private sealed record Volume(string DeviceId, float Level, bool Mute);
    private sealed record Saved(List<Default> Defaults, List<Volume> Volumes);

    public AudioTakeover(MMDeviceEnumerator enumerator, AudioEndpoint sink, AudioEndpoint? microphone, IReadOnlyList<AudioEndpoint> speakers)
    {
        this.enumerator = enumerator;
        this.sink = sink;
        this.speakers = speakers;
        wanted.AddRange(Roles.Select(role => new Default(DataFlow.Render, role, sink.Id)));
        // An app recording from a speaker's microphone would switch that speaker into call mode.
        var bluetoothMicrophones = Devices.Active(enumerator, DataFlow.Capture).Where(e => e.IsBluetooth).Select(e => e.Id).ToHashSet();
        if (microphone != null && Roles.Any(role => Devices.DefaultId(enumerator, DataFlow.Capture, role) is { } id && bluetoothMicrophones.Contains(id)))
            wanted.AddRange(Roles.Select(role => new Default(DataFlow.Capture, role, microphone.Id)));

        saved = new Saved(
            [.. wanted.Select(w => Devices.DefaultId(enumerator, w.Flow, w.Role) is { } id ? w with { DeviceId = id } : null).OfType<Default>()],
            [.. speakers.Prepend(sink).Select(VolumeOf)]);
        Save();
        Log.Write($"Taking over: sink \"{sink.Device.FriendlyName}\", microphone \"{microphone?.Device.FriendlyName}\", saved {JsonSerializer.Serialize(saved)}");

        try
        {
            // Muted first, so apps that move over from a speaker don't sound on the PC for a moment.
            sink.Device.AudioEndpointVolume.Mute = true;
            foreach (var w in wanted) Try("Set default", () => PolicyConfig.SetDefault(w.DeviceId, w.Role));
            // The sound settings only set these two roles, so the hint below can't fix Communications.
            if (wanted.Any(w => w.Flow == DataFlow.Render && w.Role != Role.Communications && Devices.DefaultId(enumerator, w.Flow, w.Role) != w.DeviceId))
                throw new Problem($"Die Tonausgabe lässt sich nicht umstellen. Wähle in den Soundeinstellungen bei „Ausgabe“ das Gerät „{sink.Device.FriendlyName}“ und schalte dann neu ein.", "ms-settings:sound");
            foreach (var speaker in speakers) speaker.Device.AudioEndpointVolume.Mute = false;
            sink.Device.AudioEndpointVolume.NotificationGuid = Guid.NewGuid();
            sink.Device.AudioEndpointVolume.OnVolumeNotification += OnSinkVolume;
            notifications = enumerator.CreateNotificationClient();
            notifications.DefaultDeviceChanged += OnDefaultDeviceChanged;
            notifications.DeviceStateChanged += (_, e) =>
            {
                if (e.DeviceId == sink.Id && e.NewState != DeviceState.Active) LoseSink();
            };
            notifications.DeviceRemoved += (_, e) =>
            {
                if (e.DeviceId == sink.Id) LoseSink();
            };
            volumeKeys = new VolumeKeys(
                step => VolumeKeysChanged?.Invoke((float)Math.Clamp(Math.Round(sink.Device.AudioEndpointVolume.MasterVolumeLevelScalar + step, 2), 0, 1)),
                ToggleSpeakerMute);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The volume keys, or a hotkey driver through the muted default output, set this level; it belongs to the speakers.</summary>
    public event Action<float>? VolumeKeysChanged;

    /// <summary>The PC's own output went away, so Windows plays the original sound elsewhere, undelayed.</summary>
    public event Action? SinkLost;

    /// <summary>Sets both speakers, and the muted default output so that the volume keys continue from there.</summary>
    public void SetVolume(float level)
    {
        SetSpeakerVolume(level);
        if (!disposed) sink.Device.AudioEndpointVolume.MasterVolumeLevelScalar = level;
    }

    public void SetSpeakerVolume(float level)
    {
        if (disposed) return;
        foreach (var speaker in speakers)
        {
            speaker.Device.AudioEndpointVolume.MasterVolumeLevelScalar = level;
            speaker.Device.AudioEndpointVolume.Mute = false;
        }
    }

    /// <summary>
    /// Unmutes the microphone and raises a low level for the measurement: the mute key of many laptops mutes
    /// the endpoint, which then records only zeros. <see cref="CloseMicrophone"/>, <see cref="Dispose"/> and a crash restore undo it.
    /// </summary>
    public void OpenMicrophone(AudioEndpoint microphone)
    {
        if (disposed) return;
        if (!saved.Volumes.Exists(v => v.DeviceId == microphone.Id))
        {
            saved.Volumes.Add(VolumeOf(microphone));
            Save();
        }
        var volume = microphone.Device.AudioEndpointVolume;
        volume.Mute = false;
        volume.MasterVolumeLevelScalar = Math.Max(volume.MasterVolumeLevelScalar, 0.8f);
    }

    public void CloseMicrophone(AudioEndpoint microphone)
    {
        if (!disposed && saved.Volumes.Find(v => v.DeviceId == microphone.Id) is { } v) Try("Restore microphone", () => Apply(enumerator, v));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        volumeKeys?.Dispose();
        notifications?.Dispose();
        sink.Device.AudioEndpointVolume.OnVolumeNotification -= OnSinkVolume;
        Restore(enumerator, saved);
    }

    public static void RestoreAfterCrash(MMDeviceEnumerator enumerator)
    {
        if (!File.Exists(SavedPath)) return;
        Log.Write("Restoring the audio settings the previous run left behind");
        try
        {
            Restore(enumerator, JsonSerializer.Deserialize<Saved>(File.ReadAllText(SavedPath))!);
        }
        catch (JsonException e)
        {
            Log.Error("Saved settings unreadable", e);
            File.Delete(SavedPath);
        }
    }

    private static void Restore(MMDeviceEnumerator enumerator, Saved saved)
    {
        foreach (var d in saved.Defaults) Try("Restore default", () => PolicyConfig.SetDefault(d.DeviceId, d.Role));
        foreach (var v in saved.Volumes) Try("Restore volume", () => Apply(enumerator, v));
        File.Delete(SavedPath);
    }

    private static Volume VolumeOf(AudioEndpoint endpoint) =>
        new(endpoint.Id, endpoint.Device.AudioEndpointVolume.MasterVolumeLevelScalar, endpoint.Device.AudioEndpointVolume.Mute);

    private static void Apply(MMDeviceEnumerator enumerator, Volume v)
    {
        var volume = enumerator.GetDevice(v.DeviceId).AudioEndpointVolume;
        volume.MasterVolumeLevelScalar = v.Level;
        volume.Mute = v.Mute;
    }

    private void Save() => File.WriteAllText(SavedPath, JsonSerializer.Serialize(saved));

    // A device may be gone by now; carry on with the rest.
    private static bool Try(string context, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            Log.Error(context, e);
            return false;
        }
    }

    private void ToggleSpeakerMute()
    {
        if (disposed) return;
        bool mute = !speakers[0].Device.AudioEndpointVolume.Mute;
        foreach (var speaker in speakers) speaker.Device.AudioEndpointVolume.Mute = mute;
    }

    // Fallback for hotkey drivers that set the endpoint directly instead of sending volume keys.
    private void OnSinkVolume(AudioVolumeNotificationData data)
    {
        if (disposed || data.EventContext == sink.Device.AudioEndpointVolume.NotificationGuid) return;
        if (!data.Muted)
        {
            Log.Write("The PC's own output was unmuted, muting it again");
            sink.Device.AudioEndpointVolume.Mute = true;
        }
        VolumeKeysChanged?.Invoke(data.MasterVolume);
    }

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs args)
    {
        if (disposed || wanted.Find(w => w.Flow == args.Flow && w.Role == args.Role) is not { } w || args.DeviceId == w.DeviceId) return;
        Log.Write($"Default {args.Flow} {args.Role} changed to {args.DeviceId}, switching back");
        if (!Try("Switch default back", () => PolicyConfig.SetDefault(w.DeviceId, w.Role)) && w.Flow == DataFlow.Render) LoseSink();
    }

    private void LoseSink()
    {
        if (disposed) return;
        Log.Write("The PC's own output is gone");
        SinkLost?.Invoke();
    }
}
