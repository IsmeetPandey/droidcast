using System.Windows;

namespace DroidCast.App;

/// <summary>
/// WPF application entry point handling CLI flags such as <c>--diag</c>.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var viewModel = new MainViewModel();
        if (e.Args.Any(arg => string.Equals(arg, "--diag", StringComparison.OrdinalIgnoreCase)))
        {
            viewModel.IsDiagnosticsVisible = true;
        }

        var mainWindow = new MainWindow(viewModel);
        MainWindow = mainWindow;
        mainWindow.Show();
    }
}
