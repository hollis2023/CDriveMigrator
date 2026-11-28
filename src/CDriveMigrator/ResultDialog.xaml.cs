using System.Windows;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Services;

namespace CDriveMigrator;

public partial class ResultDialog : Window
{
    private readonly PathCopyActions _copy;

    public ResultDialog(string title, string message, PathCopyActions? copy = null)
    {
        InitializeComponent();
        Title = title;
        BodyBox.Text = message ?? "";
        _copy = copy ?? new PathCopyActions(new WpfClipboardService(), new WindowsShellService(), s => StatusText.Text = s);
    }

    public static void Show(Window? owner, string title, string message, PathCopyActions? copy = null)
    {
        var dlg = new ResultDialog(title, message, copy);
        if (owner != null) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
    }

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        _copy.TryCopy(BodyBox.Text, out var status);
        StatusText.Text = status;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
