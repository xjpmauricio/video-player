using System.Windows;

namespace TvPlayer;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e)
    {
        LibVLCSharp.Shared.Core.Initialize();
        var w = new MainWindow(e.Args.FirstOrDefault());
        w.Show();
    }
}
