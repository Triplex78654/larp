using System.Windows;

namespace Triplex;

public partial class App : Application
{
    void OnStartup(object sender, StartupEventArgs e)
    {
        if (e.Args.Contains("--selftest")) { Shutdown(Core.SelfTest()); return; }
        new MainWindow().Show();
    }
}
