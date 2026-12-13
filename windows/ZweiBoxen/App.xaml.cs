using System.Runtime.InteropServices;
using System.Windows;
using NAudio.CoreAudioApi;

namespace ZweiBoxen;

public partial class App : Application
{
    // Also keeps a second copy from starting: two would fight over the default device and the speakers.
    private static EventWaitHandle? showWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, "ZweiBoxen", out bool first);
        if (!first)
        {
            // This process was just started by the user, so it may hand the foreground to the running one.
            AllowSetForegroundWindow(-1);
            showWindow.Set();
            Shutdown();
            return;
        }

        Log.Write($"Start, Windows {Environment.OSVersion.Version}");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Write($"Unhandled: {args.ExceptionObject}");
            // The process ends now; without this the PC stays silent on its muted output.
            AudioTakeover.RestoreAfterCrash(new MMDeviceEnumerator());
        };
        Model model;
        try
        {
            model = new Model();
        }
        catch (Exception ex)
        {
            Log.Error("Start", ex);
            MessageBox.Show($"Zwei Boxen kann nicht starten. Die Einzelheiten stehen in {Log.FilePath}.", "Zwei Boxen");
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            model.Fail(args.Exception);
        };
        Exit += (_, _) => model.TurnOff();
        SessionEnding += (_, _) => model.TurnOff();
        MainWindow = new MainWindow(model);
        MainWindow.Show();
        ThreadPool.RegisterWaitForSingleObject(showWindow, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
            MainWindow.Activate();
        }), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
