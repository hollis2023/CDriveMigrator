using System.Windows;

namespace CDriveMigrator;

public enum DeleteChoice { No, Yes, ViewDiff }

/// <summary>删除备份的安全检查确认框：是 / 否 / 查看差异（默认"否"）。正文可选中复制。</summary>
public partial class ChoiceDialog : Window
{
    public DeleteChoice Choice { get; private set; } = DeleteChoice.No;

    public ChoiceDialog(string title, string message, bool showDiff)
    {
        InitializeComponent();
        Title = title;
        BodyBox.Text = message;
        DiffButton.Visibility = showDiff ? Visibility.Visible : Visibility.Collapsed;
    }

    public static DeleteChoice Ask(Window? owner, string title, string message, bool showDiff = true)
    {
        var dlg = new ChoiceDialog(title, message, showDiff);
        if (owner != null) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
        return dlg.Choice;
    }

    private void Yes_Click(object sender, RoutedEventArgs e) { Choice = DeleteChoice.Yes; DialogResult = true; }
    private void No_Click(object sender, RoutedEventArgs e) { Choice = DeleteChoice.No; DialogResult = false; }
    private void Diff_Click(object sender, RoutedEventArgs e) { Choice = DeleteChoice.ViewDiff; DialogResult = true; }
}
