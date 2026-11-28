using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CDriveMigrator.ViewModels;

namespace CDriveMigrator;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
    }

    private void LogBox_TextChanged(object sender, TextChangedEventArgs e) => LogBox.ScrollToEnd();

    /// <summary>
    /// Ctrl+C：若路径单元格内已选中文字，交给 TextBox 原生复制；否则复制所选行的源路径（有目标时为「源 + Tab + 目标」）。
    /// </summary>
    private void PathGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (Keyboard.FocusedElement is TextBox tb && tb.SelectionLength > 0) return;
        if (sender is not DataGrid grid || DataContext is not MainViewModel vm) return;
        var items = grid.SelectedItems.Cast<object>().ToList();
        if (items.Count == 0 && grid.CurrentItem != null) items.Add(grid.CurrentItem);
        if (vm.CopyStandardCommand.CanExecute(items))
        {
            vm.CopyStandardCommand.Execute(items);
            e.Handled = true;
        }
    }

    /// <summary>右键空白处已选中的行时保持多选；右键未选中的行则改为只选该行，以便菜单作用于它。</summary>
    private void PathGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid) return;
        var row = FindParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row == null || row.IsSelected) return;
        grid.SelectedItems.Clear();
        row.IsSelected = true;
        grid.CurrentItem = row.Item;
    }

    /// <summary>点击路径 TextBox 时同步选中所在行（按住 Ctrl/Shift 时不清除已有选择）。</summary>
    private void PathCell_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DependencyObject d) return;
        var row = FindParent<DataGridRow>(d);
        var grid = FindParent<DataGrid>(d);
        if (row == null || grid == null || row.IsSelected) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            grid.SelectedItems.Clear();
        row.IsSelected = true;
        grid.CurrentItem = row.Item;
    }

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T match) return match;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }
}
