using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace TwoSpeakers;

/// <summary>
/// Takes the volume keys before Windows sees them. Windows would apply them to the muted default output and
/// unmute it, so every press would play the original sound undelayed on the PC.
/// </summary>
sealed class VolumeKeys : IDisposable
{
    private const int KeyboardLowLevel = 13, KeyDown = 0x0100, SystemKeyDown = 0x0104;
    private const int VolumeMute = 0xAD, VolumeDown = 0xAE, VolumeUp = 0xAF;
    // Windows steps 2 % per press.
    private const double Step = 0.02;

    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Action<double> step;
    private readonly Action mute;
    // Held in a field: Windows calls the delegate long after the constructor, so it must not be collected.
    private readonly HookProc proc;
    private readonly nint hook;

    /// <summary>Installs the hook on the calling thread, which needs a message loop.</summary>
    public VolumeKeys(Action<double> step, Action mute)
    {
        this.step = step;
        this.mute = mute;
        proc = OnKey;
        hook = SetWindowsHookEx(KeyboardLowLevel, proc, GetModuleHandle(null), 0);
        if (hook == 0) Log.Write($"Volume key hook failed: {Marshal.GetLastPInvokeError()}");
    }

    public void Dispose()
    {
        if (hook != 0) UnhookWindowsHookEx(hook);
    }

    private nint OnKey(int code, nint message, nint data)
    {
        int key = code >= 0 ? Marshal.ReadInt32(data) : 0;
        if (key is not (VolumeUp or VolumeDown or VolumeMute)) return CallNextHookEx(hook, code, message, data);
        // Windows drops a hook that answers too slowly, so the endpoints are set afterwards.
        if (message is KeyDown or SystemKeyDown)
            dispatcher.BeginInvoke(key == VolumeMute ? mute : () => step(key == VolumeUp ? Step : -Step));
        return 1;
    }

    private delegate nint HookProc(int code, nint message, nint data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int hookType, HookProc proc, nint module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
}
