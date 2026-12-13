using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace TwoSpeakers;

/// <param name="AdapterId">Instance id of the driver behind the endpoint, e.g. "BTHENUM\..." for a Bluetooth speaker.</param>
sealed record AudioEndpoint(MMDevice Device, string AdapterId, Guid Container, bool IsDefault)
{
    public string Id => Device.ID;
    public string Name => Device.DeviceFriendlyName;

    /// <summary>A Bluetooth speaker's stereo output; on Windows 11 its combined endpoint.</summary>
    public bool IsBluetoothStereo => AdapterId.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase);

    public bool IsBluetooth => IsBluetoothStereo || AdapterId.StartsWith(@"BTHHFENUM\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Known not to be Bluetooth. An endpoint whose driver could not be read might be a speaker, so it is never muted or recorded.</summary>
    public bool IsPcDevice => AdapterId != "" && !IsBluetooth;
}

/// <summary>
/// Tells endpoints apart by their driver, not by their localized names: Bluetooth stereo outputs come from
/// BTHENUM, hands-free endpoints from BTHHFENUM. Opening a hands-free endpoint or a speaker's microphone
/// switches the speaker into call mode (mono, 16 kHz, quiet), so neither is ever used.
/// </summary>
static class Devices
{
    private static readonly PropertyKey ContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    private static readonly Guid ComputerContainer = new("00000000-0000-0000-ffff-ffffffffffff");

    public static List<AudioEndpoint> Speakers(MMDeviceEnumerator enumerator) =>
        [.. Active(enumerator, DataFlow.Render).Where(e => e.IsBluetoothStereo).OrderBy(e => e.Id, StringComparer.Ordinal)];

    /// <summary>The PC's own output (built-in speakers, headphone jack, monitor) that takes the original sound while it is muted.</summary>
    public static AudioEndpoint? Sink(MMDeviceEnumerator enumerator) => PcDevice(enumerator, DataFlow.Render);

    public static AudioEndpoint? Microphone(MMDeviceEnumerator enumerator) => PcDevice(enumerator, DataFlow.Capture);

    public static List<AudioEndpoint> Active(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        string? defaultId = DefaultId(enumerator, flow);
        return [.. enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active).Select(d => Describe(enumerator, d, d.ID == defaultId))];
    }

    private static AudioEndpoint? PcDevice(MMDeviceEnumerator enumerator, DataFlow flow) =>
        Active(enumerator, flow).Where(e => e.IsPcDevice)
            .OrderByDescending(e => e.Container == ComputerContainer).ThenByDescending(e => e.IsDefault).FirstOrDefault();

    public static string? DefaultId(MMDeviceEnumerator enumerator, DataFlow flow, Role role = Role.Console) =>
        enumerator.TryGetDefaultAudioEndpoint(flow, role, out var device) ? device.ID : null;

    /// <summary>Writes every endpoint with its properties to the log; the first run on a new PC shows what Windows reports there.</summary>
    public static void LogAll(MMDeviceEnumerator enumerator)
    {
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            string? defaultId = DefaultId(enumerator, flow);
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active | DeviceState.Unplugged))
            {
                try
                {
                    var endpoint = Describe(enumerator, device, device.ID == defaultId);
                    bool safeToOpen = device.State == DeviceState.Active && (endpoint.IsPcDevice || flow == DataFlow.Render && endpoint.IsBluetoothStereo);
                    string format = "-";
                    if (safeToOpen)
                    {
                        using var client = device.CreateAudioClient();
                        format = client.MixFormat.ToString();
                    }
                    Log.Write($"{flow} {device.State} \"{device.FriendlyName}\" id={device.ID} adapter={endpoint.AdapterId} container={endpoint.Container} default={endpoint.IsDefault} format={format}");
                }
                catch (COMException e)
                {
                    Log.Error($"{flow} {device.ID}", e);
                }
            }
        }
    }

    private static AudioEndpoint Describe(MMDeviceEnumerator enumerator, MMDevice device, bool isDefault) =>
        new(device, AdapterId(enumerator, device), device.Properties.TryGetValue<Guid>(ContainerId, out var container) ? container : Guid.Empty, isDefault);

    private static string AdapterId(MMDeviceEnumerator enumerator, MMDevice device)
    {
        try
        {
            using var adapter = enumerator.GetDevice(device.DeviceTopology.GetConnector(0).ConnectedToDeviceId);
            return adapter.Properties.TryGetValue<string>(PropertyKeys.PKEY_Device_InstanceId, out var id) ? id : "";
        }
        catch (Exception)
        {
            // Virtual devices often have no connector; the device dump shows them with an empty id.
            return "";
        }
    }
}
