namespace CDriveMigrator.Core.Cleanup;

/// <summary>一个清理位置。RootPattern 中可以有一段 "*"（如浏览器的多个配置文件）。</summary>
public sealed record CleanupTarget
{
    public required string RootPattern { get; init; }
    public string FilePattern { get; init; } = "*";
    public bool Recursive { get; init; } = true;
    /// <summary>只删除最后修改时间早于 N 小时的文件（避免删掉正在使用的临时文件）。</summary>
    public double MinAgeHours { get; init; }
    /// <summary>删除后清理空子目录（根目录本身永远保留）。</summary>
    public bool RemoveEmptyDirectories { get; init; } = true;
}

public sealed record CleanupCategory
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public IReadOnlyList<CleanupTarget> Targets { get; init; } = Array.Empty<CleanupTarget>();
    public bool RequiresAdmin { get; init; }
    public bool DefaultSelected { get; init; }
    /// <summary>这些进程运行时跳过该类别（例如浏览器缓存需先关闭浏览器）。</summary>
    public IReadOnlyList<string> BlockingProcesses { get; init; } = Array.Empty<string>();
}

/// <summary>明确不提供的"清理"操作，在 UI 与 README 中说明原因。</summary>
public static class NotOfferedCleanups
{
    public static readonly (string Name, string Reason)[] Items =
    {
        ("WinSxS /ResetBase", "会永久移除已安装更新的回退能力；如需请自行使用 DISM 并理解后果"),
        ("Windows.old", "包含回退到旧版本 Windows 的数据；请通过 设置 > 系统 > 存储 > 临时文件 自行决定"),
        ("SoftwareDistribution", "Windows 更新组件正在使用，误删可能导致更新失败"),
        ("Prefetch", "删除后系统启动反而变慢，几乎不释放空间"),
        ("C:\\Windows\\Installer", "MSI 修复/卸载所需，删除后程序可能无法卸载"),
        ("休眠文件/页面文件", "属于系统设置范畴（powercfg / 虚拟内存设置），本工具不修改"),
        ("系统还原点", "属于系统保护设置，本工具不修改"),
    };
}
