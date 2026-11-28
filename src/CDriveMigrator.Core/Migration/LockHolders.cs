using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Migration;

/// <summary>占用某个文件的进程。How："句柄" 或 "已加载模块"（DLL 被进程加载时不一定有文件句柄）。</summary>
public sealed record LockHolder(int Pid, string ProcessName, string? ImagePath, string HeldPath, string How)
{
    public string BaseName => ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ProcessName[..^4] : ProcessName;
    public bool IsProtected => KnownAppProcesses.IsProtectedFromKill(BaseName);
    public bool IsExplorer => string.Equals(BaseName, "explorer", StringComparison.OrdinalIgnoreCase);
    public string ExeName => BaseName + ".exe";
}

/// <summary>
/// 只读地找出占用文件的进程（句柄表 + 进程已加载模块列表）。实现不得关闭句柄、不得结束进程、不得注入。
/// </summary>
public interface ILockedFileHolderFinder
{
    IReadOnlyList<LockHolder> FindHolders(string root, IReadOnlyList<string> lockedFiles, TimeSpan budget, CancellationToken ct = default);
}

/// <summary>组装"删除备份"结果说明文字（可单测）。</summary>
public static class BackupDeleteMessages
{
    public static bool LooksLikeShellExtension(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        var lower = path.ToLowerInvariant();
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
               && (lower.Contains("shellext") || lower.Contains("contextmenu") || lower.Contains("shell_ext") || lower.Contains("\\shell"));
    }

    public static string DescribeHolders(IReadOnlyList<LockHolder> holders, IReadOnlyList<LockedEntry> locked)
    {
        var parts = new List<string>();
        foreach (var g in holders.GroupBy(h => h.ExeName, StringComparer.OrdinalIgnoreCase))
        {
            var h = g.First();
            var shell = h.IsExplorer && (g.Any(x => x.How == "已加载模块") || g.Any(x => LooksLikeShellExtension(x.HeldPath)) || locked.Any(l => LooksLikeShellExtension(l.Path)));
            parts.Add($"被 {h.ExeName} 占用{(shell ? "（右键菜单扩展）" : "")}");
        }
        return string.Join("、", parts);
    }

    /// <summary>
    /// 删除结果主消息。pending 完整 → 「…已登记重启后删除…」；否则说明删不掉的原因。
    /// </summary>
    public static string Describe(TreeDeleteResult r, IReadOnlyList<LockHolder> holders)
    {
        if (r.Deleted) return "备份已删除，C 盘空间已释放";
        var freed = $"已删除可删除的部分，释放 {SizeFormatter.Format(r.FreedBytes)}（{r.FilesDeleted} 个文件）";
        var sample = r.LockedFiles.Count > 0 ? r.LockedFiles[0].Path : r.OtherFailures.FirstOrDefault()?.Path ?? "";
        var who = DescribeHolders(holders, r.LockedFiles);
        var anyExplorer = holders.Any(h => h.IsExplorer);
        var shellExt = r.LockedFiles.Any(l => LooksLikeShellExtension(l.Path));
        if (string.IsNullOrEmpty(who) && shellExt)
            who = "可能被 explorer.exe 占用（右键菜单扩展）";

        string tip;
        if (anyExplorer || (holders.Count == 0 && shellExt))
            tip = "也可在任务管理器中重启 Windows 资源管理器后再点删除";
        else if (holders.Count > 0 && holders.All(h => h.IsProtected))
            tip = "占用者是系统进程，本工具不会结束它；也可重启电脑后再点删除";
        else if (holders.Count > 0)
            tip = "也可关闭上述程序后再点删除";
        else
            tip = "也可重启电脑后再点删除";

        if (r.PendingRebootComplete)
        {
            var lead = string.IsNullOrEmpty(who) ? $"剩余 {r.LockedFiles.Count} 个文件被占用" : who;
            return $"{lead}，已登记重启后删除；{tip}。{freed}；重启后删除 {r.LockedFiles.Count} 个被占用的文件（如 {sample}）。";
        }

        var reasons = new List<string>();
        if (r.LockedFiles.Count > 0)
            reasons.Add($"{r.LockedFiles.Count} 个文件被占用{(string.IsNullOrEmpty(who) ? "" : "（" + who + "）")}，如 {r.LockedFiles[0].Path}");
        if (r.OtherFailures.Count > 0)
            reasons.Add($"{r.OtherFailures.Count} 项因其他原因删除失败，如 {r.OtherFailures[0].Path}：{r.OtherFailures[0].Error}");
        if (r.ScheduleFailures.Count > 0)
            reasons.Add($"登记重启后删除失败 {r.ScheduleFailures.Count} 项：{r.ScheduleFailures[0]}");
        return $"未能完全删除备份：{string.Join("；", reasons)}。{freed}；{tip}。";
    }
}
