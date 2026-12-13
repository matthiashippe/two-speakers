using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TwoSpeakers;

public partial class MainWindow : Window
{
    private readonly Model model;

    internal MainWindow(Model model)
    {
        InitializeComponent();
        DataContext = this.model = model;
        // The window grows when it is switched on; it must stay reachable on small laptop screens.
        MaxHeight = SystemParameters.WorkArea.Height;
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (Top + ActualHeight > area.Bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int useImmersiveDarkMode = 20;
        int on = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, useImmersiveDarkMode, ref on, sizeof(int));
    }

    private async void TogglePower(object sender, RoutedEventArgs e)
    {
        if (model.IsOn) model.TurnOff();
        else await model.TurnOn();
    }

    private async void Calibrate(object sender, RoutedEventArgs e) => await model.Calibrate();

    private void Identify(object sender, RoutedEventArgs e) => model.Identify(((SpeakerCard)((FrameworkElement)sender).DataContext).Number);

    private void OpenBluetooth(object sender, RoutedEventArgs e) => Open("ms-settings:bluetooth");

    private void OpenSettings(object sender, RoutedEventArgs e) => Open(model.SettingsLink!);

    private void OpenLog(object sender, RoutedEventArgs e) => Open(Log.FilePath);

    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
