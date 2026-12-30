using System.Windows;
using LocationConsole.Core.Devices;
using LocationConsole.Core.Places;
using LocationConsole.Devices;

namespace LocationConsole;

public partial class App : Application
{
    private Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // 2 つ動くと、同じ iPhone と記録を取り合う。
        _single = new Mutex(initiallyOwned: true, @"Local\LocationConsole", out var first);
        if (!first)
        {
            MessageBox.Show("Location Console はすでに起動しています。", "Location Console", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocationConsole");
        var python = DeviceHostProcess.FindPython(AppContext.BaseDirectory);
        var arguments = DeviceHostProcess.DefaultArguments;
        var recoveryFile = "recovery.json";
        var placesFile = "places.json";
        string? simulated = null;
#if DEBUG
        simulated = Environment.GetEnvironmentVariable("LOCATIONCONSOLE_FAKE_HOST");
        if (!string.IsNullOrEmpty(simulated) && python is not null)
        {
            var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(python)!, "..", "..", "tests", "fake_host.py"));
            arguments = ["-I", "-X", "utf8", script, "--scenario", simulated];
            recoveryFile = "recovery-simulated.json"; // 実機の記録と混ぜない
            placesFile = "places-simulated.json";
        }
#endif

        var recovery = RecoveryStore.Load(Path.Combine(data, recoveryFile), TimeProvider.System);
        var viewModel = new MainViewModel(
            () => new DeviceHostProcess(python, arguments, TimeProvider.System),
            recovery,
            action => Dispatcher.BeginInvoke(action));
        var window = new MainWindow(viewModel, new PlacePanel(PlaceBook.Load(Path.Combine(data, placesFile))), Path.Combine(data, "tiles"));
        if (!string.IsNullOrEmpty(simulated))
            window.Title += "（模擬端末）";
        SessionEnding += (_, _) => window.AllowClose();
        MainWindow = window;
        window.Show();
    }
}
