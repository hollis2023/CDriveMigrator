using System.Windows;
using System.Windows.Threading;

namespace CDriveMigrator;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        base.OnStartup(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ResultDialog.Show(Current?.MainWindow, "C盘迁移助手", "发生未处理的错误：\n" + e.Exception.Message);
        e.Handled = true;
    }
}
