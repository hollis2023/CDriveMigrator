using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Risk;

namespace CDriveMigrator.Core.Scanning;

/// <summary>
/// 统计目录大小与内容特征。不跟随联接/符号链接（只计数），遇到无权限目录计数后跳过。
/// 跨平台实现（单元测试可在 Linux 上跑）。
/// </summary>
public static class DirectorySizer
{
    public static DirectoryStats Measure(string root, long maxEntries = 5_000_000, CancellationToken ct = default)
    {
        long bytes = 0, files = 0, entries = 0;
        int reparse = 0, drivers = 0, exes = 0, inaccessible = 0;
        bool truncated = false;
        var markers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };

        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerator<FileSystemInfo> it;
            try
            {
                it = dir.EnumerateFileSystemInfos("*", options).GetEnumerator();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                inaccessible++;
                continue;
            }

            using (it)
            {
                while (true)
                {
                    FileSystemInfo info;
                    try
                    {
                        if (!it.MoveNext()) break;
                        info = it.Current;
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                    {
                        inaccessible++;
                        break;
                    }

                    if (++entries > maxEntries) { truncated = true; stack.Clear(); break; }

                    if (RiskKeywords.IsMarkerName(info.Name)) markers.Add(info.Name);

                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        reparse++;
                        continue; // 不跟随
                    }

                    if (info is DirectoryInfo sub)
                    {
                        stack.Push(sub);
                    }
                    else if (info is FileInfo fi)
                    {
                        files++;
                        try { bytes += fi.Length; } catch (IOException) { inaccessible++; }
                        var ext = fi.Extension;
                        if (ext.Equals(".sys", StringComparison.OrdinalIgnoreCase)) drivers++;
                        else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) exes++;
                    }
                }
            }
        }

        return new DirectoryStats
        {
            TotalBytes = bytes,
            FileCount = files,
            InnerReparsePoints = reparse,
            DriverFiles = drivers,
            ExecutableFiles = exes,
            InaccessibleEntries = inaccessible,
            Truncated = truncated,
            Markers = markers.ToArray(),
        };
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            var di = new DirectoryInfo(path);
            return di.Exists && ((di.Attributes & FileAttributes.ReparsePoint) != 0 || di.LinkTarget != null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
