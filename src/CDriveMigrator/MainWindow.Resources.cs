using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using CDriveMigrator.ViewModels;

namespace CDriveMigrator;

public partial class MainWindow
{
    private static readonly HashSet<string> ClosableResourceApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "WorkBuddy-app", "WorkBuddy", "Weixin", "WeChat", "WXWork",
        "Feishu", "DingTalk", "BaiduNetdisk", "cloudmusic", "Snipaste", "wps", "wpp", "et", "notepad",
    };

    private static readonly HashSet<string> ProtectedResourceApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "ChatGPT", "codex", "ToDesk", "青山", "tailscaled", "vmwp", "vmmem", "vmmemWSL", "vmms",
        "vmcompute", "hns", "System", "svchost", "MsMpEng", "explorer", "dwm",
    };

    private bool _resourceActionRunning;

    private sealed record ResourceProcess(int Id, string Name, long Start, TimeSpan Cpu, long PrivateBytes, bool CanClose);
    private sealed class ResourceRow(string name, int count, double cpuPercent, double privateMiB,
        string advice, ResourceProcess[] targets) : ObservableObject
    {
        private bool _isChecked;

        public string Name { get; } = name;
        public int Count { get; } = count;
        public double CpuPercent { get; } = cpuPercent;
        public double PrivateMiB { get; } = privateMiB;
        public string Advice { get; } = advice;
        public ResourceProcess[] Targets { get; } = targets;
        public bool CanClose => Targets.Length > 0;
        public bool IsChecked
        {
            get => _isChecked;
            set => Set(ref _isChecked, CanClose && value);
        }
    }
    private sealed record ResourceSample(ulong AvailableBytes, double SystemCpu, ResourceRow[] Rows);

    private async void ResourceRefresh_Click(object sender, RoutedEventArgs e)
    {
        await RunResourceAction(async () => ShowResourceSample(await MeasureResources()));
    }

    private void ResourceSelectClosable_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in ResourceGrid.Items.Cast<ResourceRow>())
            row.IsChecked = row.CanClose;
        UpdateResourceSelection();
    }

    private void ResourceCheck_Click(object sender, RoutedEventArgs e) => UpdateResourceSelection();

    private void UpdateResourceSelection()
    {
        var rows = ResourceGrid.Items.Cast<ResourceRow>();
        int count = rows.Count(row => row.IsChecked);
        ResourceSelectClosable.IsEnabled = !_resourceActionRunning && rows.Any(row => row.CanClose);
        ResourceOptimize.IsEnabled = !_resourceActionRunning && count > 0;
        ResourceSelectionCount.Text = $"已勾选 {count} 项";
    }

    private async void ResourceRelease_Click(object sender, RoutedEventArgs e)
    {
        await RunResourceAction(async () =>
        {
            var before = await MeasureResources();
            var targets = before.Rows.SelectMany(row => row.Targets).ToArray();
            if (targets.Length == 0)
            {
                ShowResourceSample(before);
                ResourceStatus.Text += "\n没有可正常关闭的应用窗口。";
                return;
            }
            await CloseResourceApps(before, targets);
        });
    }

    private async void ResourceOptimize_Click(object sender, RoutedEventArgs e)
    {
        if (_resourceActionRunning) return;
        var targets = ResourceGrid.Items.Cast<ResourceRow>().Where(row => row.IsChecked).SelectMany(row => row.Targets).ToArray();
        if (targets.Length == 0) return;
        string apps = string.Join("、", targets.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        if (MessageBox.Show(this, $"确认已保存工作，并向以下应用发送正常关闭请求？\n\n{apps}",
            "关闭所选应用", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

        await RunResourceAction(async () =>
        {
            var before = await MeasureResources();
            await CloseResourceApps(before, targets);
        });
    }

    private async Task CloseResourceApps(ResourceSample before, ResourceProcess[] targets)
    {
        ResourceStatus.Text = "正在请求关闭应用窗口…";
        int sent = targets.Count(TryCloseResourceWindow);
        DateTime deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline && targets.Any(IsSameResourceProcess)) await Task.Delay(250);
        int exited = targets.Count(item => !IsSameResourceProcess(item));
        var after = await MeasureResources();
        ShowResourceSample(after);
        ResourceStatus.Text += $"\n处理应用：{string.Join("、", targets.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase))}。" +
            $" 已发送 {sent} 个关闭请求，{exited}/{targets.Length} 个已退出。" +
            $" 可用内存 {AsGiB(before.AvailableBytes):F2} → {AsGiB(after.AvailableBytes):F2} GiB。" +
            $" CPU {before.SystemCpu:F1}% → {after.SystemCpu:F1}%。";
        if (exited < targets.Length) ResourceStatus.Text += " 请查看应用是否正在等待保存确认或仍在托盘运行。";
}

    private async Task RunResourceAction(Func<Task> action)
    {
        if (_resourceActionRunning) return;
        _resourceActionRunning = true;
        ResourceRelease.IsEnabled = false;
        ResourceRefresh.IsEnabled = false;
        ResourceGrid.IsEnabled = false;
        UpdateResourceSelection();
        ResourceStatus.Text = "正在测量…";
        try { await action(); }
        catch (Exception ex) { ResourceStatus.Text = $"资源操作失败：{ex.Message}"; }
        finally
        {
            _resourceActionRunning = false;
            ResourceRelease.IsEnabled = true;
            ResourceRefresh.IsEnabled = true;
            ResourceGrid.IsEnabled = true;
            UpdateResourceSelection();
        }
    }

    private void ShowResourceSample(ResourceSample sample)
    {
        ResourceGrid.ItemsSource = sample.Rows;
        ResourceStatus.Text = $"可用物理内存 {AsGiB(sample.AvailableBytes):F2} GiB，整机 CPU {sample.SystemCpu:F1}%。私有提交内存用于比较进程，实际释放量以可用物理内存为准。";
    }

    private static async Task<ResourceSample> MeasureResources()
    {
        var before = await Task.Run(ReadResourceProcesses);
        var time = Stopwatch.StartNew();
        var systemBefore = ReadSystemTimes();
        await Task.Delay(1500);
        var systemAfter = ReadSystemTimes();
        double elapsed = time.Elapsed.TotalSeconds;
        var after = await Task.Run(ReadResourceProcesses);
        var rows = after.Values.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            double cpu = group.Sum(item => before.TryGetValue(item.Id, out var old) && old.Start == item.Start ?
                Math.Max(0, (item.Cpu - old.Cpu).TotalSeconds) : 0);
            var targets = group.Where(item => item.CanClose).ToArray();
            string advice = targets.Length > 0 ? "可关闭，先保存工作" :
                (ProtectedResourceApps.Contains(group.Key) ? "保留，系统、虚拟化、聊天或连接" : "无可关闭窗口或未适配");
            return new ResourceRow(group.Key, group.Count(), Math.Clamp(cpu / elapsed / Environment.ProcessorCount * 100, 0, 100),
                group.Sum(item => item.PrivateBytes) / (1024.0 * 1024), advice, targets);
        }).OrderByDescending(row => row.PrivateMiB).ToArray();
        ulong total = systemAfter.Total - systemBefore.Total;
        ulong idle = systemAfter.Idle - systemBefore.Idle;
        return new ResourceSample(ReadAvailableMemory(), total > 0 ? Math.Clamp((1 - (double)idle / total) * 100, 0, 100) : 0, rows);
    }

    private static Dictionary<int, ResourceProcess> ReadResourceProcesses()
    {
        var list = new Dictionary<int, ResourceProcess>();
        using var current = Process.GetCurrentProcess();
        int session = current.SessionId;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    string name = process.ProcessName;
                    long start = 0;
                    TimeSpan cpu = TimeSpan.Zero;
                    try { start = process.StartTime.ToUniversalTime().Ticks; cpu = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    bool canClose = start != 0 && !ProtectedResourceApps.Contains(name) && ClosableResourceApps.Contains(name) &&
                        process.SessionId == session && process.MainWindowHandle != IntPtr.Zero;
                    list[process.Id] = new ResourceProcess(process.Id, name, start, cpu, process.PrivateMemorySize64, canClose);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            }
        }
        return list;
    }

    private static bool TryCloseResourceWindow(ResourceProcess item)
    {
        try
        {
            using var process = Process.GetProcessById(item.Id);
            using var current = Process.GetCurrentProcess();
            return !ProtectedResourceApps.Contains(item.Name) && ClosableResourceApps.Contains(item.Name) && MatchesResourceProcess(process, item) &&
                process.SessionId == current.SessionId && process.CloseMainWindow();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException) { return false; }
    }

    private static bool IsSameResourceProcess(ResourceProcess item)
    {
        try { using var process = Process.GetProcessById(item.Id); return MatchesResourceProcess(process, item); }
        catch (Win32Exception) { return true; }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return false; }
    }

    private static bool MatchesResourceProcess(Process process, ResourceProcess item) =>
        item.Start != 0 && process.StartTime.ToUniversalTime().Ticks == item.Start &&
        process.ProcessName.Equals(item.Name, StringComparison.OrdinalIgnoreCase);

    private static double AsGiB(ulong bytes) => bytes / (1024.0 * 1024 * 1024);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, PageTotal, PageAvailable, VirtualTotal, VirtualAvailable, ExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    private static ulong ReadAvailableMemory()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return status.Available;
    }

    private static (ulong Idle, ulong Total) ReadSystemTimes()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return (idle, kernel + user);
    }
}
