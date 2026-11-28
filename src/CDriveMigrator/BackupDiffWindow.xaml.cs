using System.Text;
using System.Windows;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Services;

namespace CDriveMigrator;

/// <summary>「查看差异」：在后台线程对比备份与目标（只读、可取消、有时间上限），结果可选中复制。</summary>
public partial class BackupDiffWindow : Window
{
    private readonly IReadOnlyList<(string Backup, string Target)> _pairs;
    private readonly PathCopyActions _copy;
    private readonly CancellationTokenSource _cts = new();

    public IReadOnlyList<BackupDiffReport> Reports { get; private set; } = Array.Empty<BackupDiffReport>();

    public BackupDiffWindow(IReadOnlyList<(string Backup, string Target)> pairs, PathCopyActions? copy = null)
    {
        InitializeComponent();
        _pairs = pairs;
        _copy = copy ?? new PathCopyActions(new WpfClipboardService(), new WindowsShellService(), s => StatusText.Text = s);
        Loaded += async (_, _) => await RunAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    public static void Show(Window? owner, IReadOnlyList<(string Backup, string Target)> pairs, PathCopyActions? copy = null)
    {
        if (pairs.Count == 0) return;
        var w = new BackupDiffWindow(pairs, copy);
        if (owner != null) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
    }

    private async Task RunAsync()
    {
        var sb = new StringBuilder();
        var reports = new List<BackupDiffReport>();
        var analyzer = new BackupDiffAnalyzer(RealDiffFileSystem.Instance);
        var started = DateTime.Now;
        try
        {
            for (int i = 0; i < _pairs.Count; i++)
            {
                if (_cts.IsCancellationRequested) break;
                var (backup, target) = _pairs[i];
                StatusText.Text = $"正在对比 {i + 1}/{_pairs.Count}：{backup}";
                var left = TimeSpan.FromSeconds(60) - (DateTime.Now - started);
                if (left < TimeSpan.FromSeconds(5)) left = TimeSpan.FromSeconds(5);
                var report = await Task.Run(() => analyzer.Analyze(backup, target, new BackupDiffOptions { TimeBudget = left }, _cts.Token));
                reports.Add(report);
                if (sb.Length > 0) sb.AppendLine().AppendLine(new string('=', 72));
                sb.Append(report.Format());
                BodyBox.Text = sb.ToString();
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine().AppendLine("对比出错：" + ex.Message);
            BodyBox.Text = sb.ToString();
        }
        Reports = reports;
        CancelButton.IsEnabled = false;
        VerdictText.Text = reports.Count switch
        {
            0 => _cts.IsCancellationRequested ? "已取消。" : "没有可对比的项目。",
            1 => reports[0].Verdict,
            _ => reports.All(r => r.LooksSafe)
                ? $"{reports.Count} 项备份多出的内容都是缓存/更新/临时/旧版本文件，可以安全删除。"
                : $"{reports.Count(r => !r.LooksSafe)} 项备份有「需确认」的差异或对比未完成，详见下方。",
        };
        StatusText.Text = _cts.IsCancellationRequested ? "已取消（显示部分结果）" : "对比完成。文字可选中复制，或点「复制全部」。";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts.Cancel();

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        var text = VerdictText.Text + Environment.NewLine + BodyBox.Text;
        _copy.TryCopy(text, out var status);
        StatusText.Text = status;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
