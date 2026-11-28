using CDriveMigrator.Core.Logging;

namespace CDriveMigrator.Core.Cleanup;

public sealed record CleanupCategoryResult
{
    public required string CategoryId { get; init; }
    public required string Name { get; init; }
    public long Bytes { get; init; }
    public int Files { get; init; }
    public int Skipped { get; init; }
    public bool Blocked { get; init; }
    public string? Message { get; init; }
}

public sealed record CleanupResult(IReadOnlyList<CleanupCategoryResult> Categories, bool DryRun)
{
    public long TotalBytes => Categories.Sum(c => c.Bytes);
    public int TotalFiles => Categories.Sum(c => c.Files);
}

public interface IProcessProbe
{
    bool IsRunning(string processName);
}

public sealed class SystemProcessProbe : IProcessProbe
{
    public bool IsRunning(string processName)
    {
        var ps = System.Diagnostics.Process.GetProcessesByName(processName);
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }
}

public sealed class NoProcessProbe : IProcessProbe
{
    public static readonly NoProcessProbe Instance = new();
    public bool IsRunning(string processName) => false;
}

/// <summary>
/// 安全清理引擎：
/// - 只在白名单根目录之下操作，且清理位置本身不能是联接；
/// - 不跟随任何联接/符号链接；
/// - 只删文件，空目录只在 RemoveEmptyDirectories 时清理，清理位置根目录永远保留；
/// - 正在使用/无权限的文件跳过并计数；
/// - 支持 DryRun（预览大小）。
/// 跨平台实现，可在 Linux 上单元测试。
/// </summary>
public sealed class CleanupEngine
{
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly IProcessProbe _probe;
    private readonly ILog _log;
    private readonly Func<DateTime> _utcNow;

    public CleanupEngine(IEnumerable<string> allowedRoots, IProcessProbe? probe = null, ILog? log = null, Func<DateTime>? utcNow = null)
    {
        _allowedRoots = allowedRoots.Select(Full).ToList();
        _probe = probe ?? NoProcessProbe.Instance;
        _log = log ?? NullLog.Instance;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public CleanupResult Run(IEnumerable<CleanupCategory> categories, bool dryRun, CancellationToken ct = default)
    {
        var results = new List<CleanupCategoryResult>();
        foreach (var cat in categories)
        {
            ct.ThrowIfCancellationRequested();
            var blocking = cat.BlockingProcesses.Where(_probe.IsRunning).ToList();
            if (blocking.Count > 0)
            {
                results.Add(new CleanupCategoryResult { CategoryId = cat.Id, Name = cat.Name, Blocked = true, Message = $"请先关闭 {string.Join(", ", blocking)}" });
                _log.Warn($"[清理] {cat.Name}：{string.Join(", ", blocking)} 正在运行，跳过");
                continue;
            }
            long bytes = 0; int files = 0, skipped = 0;
            foreach (var root in cat.Targets.SelectMany(t => ExpandRoots(t.RootPattern).Select(r => (t, r))))
            {
                var (target, dir) = root;
                if (!IsSafeRoot(dir, out var why))
                {
                    _log.Warn($"[清理] 跳过 {dir}：{why}");
                    continue;
                }
                CleanDirectory(target, dir, dryRun, ref bytes, ref files, ref skipped, ct);
            }
            results.Add(new CleanupCategoryResult { CategoryId = cat.Id, Name = cat.Name, Bytes = bytes, Files = files, Skipped = skipped });
            _log.Info($"[清理{(dryRun ? "预览" : "")}] {cat.Name}：{files} 个文件，{Scanning.SizeFormatter.Format(bytes)}，跳过 {skipped}");
        }
        return new CleanupResult(results, dryRun);
    }

    /// <summary>展开 RootPattern 中的单段 "*"。</summary>
    public static IEnumerable<string> ExpandRoots(string pattern)
    {
        var norm = pattern.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var sep = Path.DirectorySeparatorChar;
        var idx = norm.IndexOf(sep + "*" + sep, StringComparison.Ordinal);
        bool trailingStar = norm.EndsWith(sep + "*", StringComparison.Ordinal);
        if (idx < 0 && !trailingStar)
        {
            if (Directory.Exists(norm)) yield return norm;
            yield break;
        }
        var parent = idx >= 0 ? norm[..idx] : norm[..^2];
        var rest = idx >= 0 ? norm[(idx + 3)..] : "";
        if (!Directory.Exists(parent)) yield break;
        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(parent).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var s in subs)
        {
            if (IsReparse(s)) continue;
            var candidate = rest.Length > 0 ? Path.Combine(s, rest) : s;
            if (Directory.Exists(candidate)) yield return candidate;
        }
    }

    public bool IsSafeRoot(string dir, out string reason)
    {
        var full = Full(dir);
        if (!_allowedRoots.Any(r => IsStrictlyUnderOrEqual(full, r)))
        {
            reason = "不在允许清理的目录白名单内";
            return false;
        }
        if (_allowedRoots.Any(r => string.Equals(full, r, StringComparison.OrdinalIgnoreCase)) && !IsTempRoot(full))
        {
            reason = "不能清空白名单根目录本身";
            return false;
        }
        // 清理位置及其祖先（白名单根之下）都不能是联接
        var cur = new DirectoryInfo(full);
        while (cur != null && _allowedRoots.Any(r => IsStrictlyUnderOrEqual(cur.FullName, r)))
        {
            if (IsReparse(cur.FullName)) { reason = "路径中包含联接/符号链接"; return false; }
            cur = cur.Parent;
        }
        reason = "";
        return true;
    }

    private bool IsTempRoot(string full) =>
        string.Equals(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar)), "Temp", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar)), "tmp", StringComparison.OrdinalIgnoreCase);

    private void CleanDirectory(CleanupTarget target, string root, bool dryRun, ref long bytes, ref int files, ref int skipped, CancellationToken ct)
    {
        var cutoff = _utcNow() - TimeSpan.FromHours(target.MinAgeHours);
        var stack = new Stack<string>();
        var visited = new List<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            visited.Add(dir);
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(dir).GetFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; continue; }

            foreach (var e in entries)
            {
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; } // 不跟随、不删除链接
                if (e is DirectoryInfo d)
                {
                    if (target.Recursive) stack.Push(d.FullName);
                    continue;
                }
                if (e is not FileInfo f) continue;
                if (!MatchesPattern(f.Name, target.FilePattern)) continue;
                if (f.LastWriteTimeUtc > cutoff) { skipped++; continue; }
                long len;
                try { len = f.Length; } catch (IOException) { skipped++; continue; }
                if (dryRun) { bytes += len; files++; continue; }
                try
                {
                    if ((f.Attributes & FileAttributes.ReadOnly) != 0) { skipped++; continue; } // 只读文件保留（保守）
                    f.Delete();
                    bytes += len;
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
        }

        if (!dryRun && target.RemoveEmptyDirectories)
        {
            foreach (var dir in visited.Where(v => !string.Equals(Full(v), Full(root), StringComparison.OrdinalIgnoreCase)).OrderByDescending(v => v.Length))
            {
                try
                {
                    if (!IsReparse(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir, false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static bool MatchesPattern(string name, string pattern)
    {
        if (pattern == "*" || pattern == "*.*") return true;
        return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);
    }

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static string Full(string p) =>
        Path.GetFullPath(p.Replace('\\', Path.DirectorySeparatorChar)).TrimEnd(Path.DirectorySeparatorChar);

    private static bool IsStrictlyUnderOrEqual(string child, string parent)
    {
        var c = Full(child);
        var p = Full(parent);
        return string.Equals(c, p, StringComparison.OrdinalIgnoreCase)
               || c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
