using System.Windows;

namespace ArchNativeViewer.App;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        var win = new MainWindow(e.Args);
        win.Show();
    }
}
