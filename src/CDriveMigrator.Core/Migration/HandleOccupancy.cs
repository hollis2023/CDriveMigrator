namespace CDriveMigrator.Core.Migration;

using CDriveMigrator.Core.Paths;

/// <summary>
/// 深度查找占用得到的一个进程：持有目标目录或其下文件的 File 句柄。
/// </summary>
public sealed record HandleOccupant(int Pid, string ProcessName, string? ImagePath, string SampleHandlePath, int HandleCount)
{
    public string Describe() =>
        string.IsNullOrEmpty(ImagePath)
            ? $"{ProcessName}（PID {Pid}，句柄 {SampleHandlePath}，共 {HandleCount} 个）"
            : $"{ProcessName}（PID {Pid}，{ImagePath}，句柄 {SampleHandlePath}，共 {HandleCount} 个）";

    public ProcessRef ToProcessRef() =>
        new(Pid, ProcessName, ImagePath, $"深度查找：持有 {SampleHandlePath}（{HandleCount} 个句柄）", SampleHandlePath);
}

/// <summary>
/// 深度查找占用：遍历系统句柄表中的 File 句柄，找出占用指定目录的进程。
/// 仅应在已提权的 Helper 中、针对当前迁移源目录按需调用。遵守总时限并可取消。
/// 实现不得关闭其他进程中的句柄、不得做注入、不得加载驱动。
/// </summary>
public sealed record HandleScanResult
{
    public IReadOnlyList<HandleOccupant> Occupants { get; init; } = Array.Empty<HandleOccupant>();
    /// <summary>系统句柄表中的句柄总数。</summary>
    public int SystemHandlesEnumerated { get; init; }
    /// <summary>实际检查过的磁盘 File 句柄数。</summary>
    public int FileHandlesConsidered { get; init; }
    /// <summary>OpenProcess（复制句柄权限）失败的进程数。</summary>
    public int OpenProcessFailedCount { get; init; }
    /// <summary>无法打开的进程名（最多 10 个，便于发现受保护进程）。</summary>
    public IReadOnlyList<string> OpenProcessFailedNames { get; init; } = Array.Empty<string>();
    public bool TableUnavailable { get; init; }

    public static HandleScanResult Empty { get; } = new();
}

/// <summary>只读列出已加载的文件系统微型筛选器名称。失败应返回空列表，不得加载/卸载筛选器。</summary>
public interface IMinifilterLister
{
    IReadOnlyList<string> ListLoadedFilters();
}

public interface IHandleOccupancyScanner
{
    HandleScanResult FindOccupants(string directory, TimeSpan budget, CancellationToken ct = default);
}

/// <summary>
/// NT 设备路径（\Device\HarddiskVolumeN\...）与 DOS 盘符路径的转换，以及目录归属判断。
/// 不访问文件系统，便于在 Linux 上单测。驱动映射通常来自 QueryDosDevice。
/// </summary>
public static class HandlePathMapper
{
    /// <summary>
    /// 根据 QueryDosDevice 风格的条目（drive 如 "C:" 或 "C:\"，device 如 "\Device\HarddiskVolume3"）
    /// 构建前缀表，按设备路径长度降序以便最长前缀匹配。
    /// </summary>
    public static IReadOnlyList<(string Device, string DriveRoot)> BuildDevicePrefixMap(
        IEnumerable<(string Drive, string Device)> dosDevices)
    {
        var list = new List<(string Device, string DriveRoot)>();
        foreach (var (drive, device) in dosDevices)
        {
            if (string.IsNullOrWhiteSpace(drive) || string.IsNullOrWhiteSpace(device)) continue;
            var d = drive.Trim();
            if (d.Length < 2 || d[1] != ':') continue;
            var letter = char.ToUpperInvariant(d[0]) + ":";
            var dev = device.Trim().TrimEnd('\\');
            if (dev.Length == 0) continue;
            list.Add((dev, letter + "\\"));
        }
        return list
            .OrderByDescending(x => x.Device.Length)
            .ThenBy(x => x.DriveRoot, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 把 \Device\HarddiskVolumeN\...、\\?\C:\...、\??\C:\... 转为规范化的 DOS 路径（C:\...）。
    /// 无法转换时返回 null。
    /// </summary>
    public static string? ToDosPath(string ntOrDosPath, IReadOnlyList<(string Device, string DriveRoot)>? map = null)
    {
        if (string.IsNullOrWhiteSpace(ntOrDosPath)) return null;
        var p = ntOrDosPath.Trim();

        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return WinPath.Normalize(@"\\" + p[8..]);
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        else if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = p[4..];

        if (p.Length >= 2 && char.IsLetter(p[0]) && p[1] == ':')
            return WinPath.Normalize(p);

        if (map is { Count: > 0 } && p.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (device, root) in map)
            {
                if (p.Equals(device, StringComparison.OrdinalIgnoreCase))
                    return WinPath.Normalize(root);
                if (p.StartsWith(device + "\\", StringComparison.OrdinalIgnoreCase))
                    return WinPath.Normalize(root + p[device.Length..].TrimStart('\\'));
            }
        }
        return null;
    }

    /// <summary>
    /// 句柄路径是否等于目标目录或位于其下（大小写不敏感、已规范化）。
    /// 句柄路径可以是 DOS 路径或 \Device\...（需提供设备映射）。
    /// </summary>
    public static bool MatchesDirectory(string handlePath, string directory,
        IReadOnlyList<(string Device, string DriveRoot)>? map = null)
    {
        if (string.IsNullOrWhiteSpace(handlePath) || string.IsNullOrWhiteSpace(directory)) return false;
        var dos = ToDosPath(handlePath, map) ?? handlePath;
        if (dos.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return false;
        return WinPath.IsSameOrUnder(dos, directory);
    }
}

/// <summary>受保护占用进程（explorer / Defender / svchost 等）的中文提示。</summary>
public static class OccupancyHints
{
    public static bool IsDefenderProcess(string name) =>
        !string.IsNullOrWhiteSpace(name) && (
            name.Equals("MsMpEng", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NisSrv", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Sense", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MpCmdRun", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SecurityHealthService", StringComparison.OrdinalIgnoreCase));

    /// <summary>若列表中含受保护进程，返回针对 explorer / Defender / svchost 等的明确建议；否则空串。</summary>
    public static string ForProtectedHolders(IEnumerable<ProcessRef> holders)
    {
        var list = holders.Where(h => KnownAppProcesses.IsProtectedFromKill(h.Name)).ToList();
        if (list.Count == 0) return string.Empty;

        var names = list.Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hints = new List<string>();
        if (names.Contains("explorer"))
            hints.Add("资源管理器（explorer）占用了该目录：请关闭在该文件夹中打开的资源管理器窗口后重试。");
        if (list.Any(h => IsDefenderProcess(h.Name)))
            hints.Add("Microsoft Defender 正在扫描或锁定该目录：请暂停实时扫描、将目录加入「受控文件夹访问」允许列表，或稍后再试。");
        if (names.Contains("svchost"))
            hints.Add("svchost 占用了该目录（可能是 Windows 搜索索引等系统服务）：请稍后重试，或暂时暂停该文件夹的索引。");

        var others = list.Where(h =>
            !h.Name.Equals("explorer", StringComparison.OrdinalIgnoreCase)
            && !IsDefenderProcess(h.Name)
            && !h.Name.Equals("svchost", StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count > 0)
        {
            var desc = string.Join("、", others.Select(h =>
                string.IsNullOrEmpty(h.ImagePath) ? $"{h.Name}（PID {h.Pid}）" : $"{h.Name}（PID {h.Pid}，{h.ImagePath}）"));
            hints.Add($"以下受保护的系统进程无法结束：{desc}。请稍后重试。");
        }
        return string.Join(" ", hints);
    }
}
