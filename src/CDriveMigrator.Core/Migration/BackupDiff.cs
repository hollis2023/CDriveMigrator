using System.Diagnostics;
using System.Text;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Migration;

/// <summary>目录树中的一个条目（只读枚举用）。</summary>
public readonly record struct FsEntry(string Name, string FullPath, bool IsDirectory, bool IsReparsePoint, long Length);

/// <summary>只读目录枚举抽象：真实实现见 <see cref="RealDiffFileSystem"/>；单测用内存实现。</summary>
public interface IDiffFileSystem
{
    bool DirectoryExists(string path);
    /// <summary>列出直接子项；无法访问时抛出或返回空，由调用方计入"无法读取"。</summary>
    IEnumerable<FsEntry> Enumerate(string directory);
}

public sealed class RealDiffFileSystem : IDiffFileSystem
{
    public static RealDiffFileSystem Instance { get; } = new();

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public IEnumerable<FsEntry> Enumerate(string directory)
    {
        var di = new DirectoryInfo(directory);
        var opts = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, RecurseSubdirectories = false, ReturnSpecialDirectories = false };
        foreach (var info in di.EnumerateFileSystemInfos("*", opts))
        {
            var reparse = (info.Attributes & FileAttributes.ReparsePoint) != 0;
            if (info is DirectoryInfo)
                yield return new FsEntry(info.Name, info.FullName, true, reparse, 0);
            else
                yield return new FsEntry(info.Name, info.FullName, false, reparse, reparse ? 0 : ((FileInfo)info).Length);
        }
    }
}

public enum DiffCategory
{
    /// <summary>备份与目标没有差异（备份多出的为 0）。</summary>
    NoDifference,
    /// <summary>缓存/更新/临时/下载/日志/崩溃转储/安装包等，可安全删除。</summary>
    CacheOrUpdate,
    /// <summary>程序升级后被删除的旧版本目录（目标里有另一个版本目录）。</summary>
    OldVersion,
    /// <summary>无法判断，需要用户确认。</summary>
    NeedsConfirm,
}

public sealed record DiffRow
{
    /// <summary>1 = 顶层子目录，2 = 第二层子目录。</summary>
    public int Level { get; init; }
    /// <summary>相对备份根的路径（反斜杠分隔）；"(根目录下的文件)" 表示直接位于根下的文件。</summary>
    public required string RelativePath { get; init; }
    public required string Name { get; init; }
    public long BackupBytes { get; set; }
    public long BackupFiles { get; set; }
    public long TargetBytes { get; set; }
    public long TargetFiles { get; set; }
    public long OnlyInBackupBytes { get; set; }
    public long OnlyInBackupFiles { get; set; }
    /// <summary>OnlyInBackup 中属于缓存/更新/旧版本类的字节数。</summary>
    public long OnlyInBackupSafeBytes { get; set; }
    public bool ExistsInTarget { get; set; }
    public DiffCategory Category { get; set; }
    public List<DiffRow> Children { get; } = new();
}

public sealed record BackupDiffReport
{
    public required string BackupPath { get; init; }
    public required string TargetPath { get; init; }
    public long BackupBytes { get; init; }
    public long BackupFiles { get; init; }
    public long TargetBytes { get; init; }
    public long TargetFiles { get; init; }
    public long OnlyInBackupBytes { get; init; }
    public long OnlyInBackupFiles { get; init; }
    public long OnlyInBackupSafeBytes { get; init; }
    public long OnlyInBackupNeedsConfirmBytes => OnlyInBackupBytes - OnlyInBackupSafeBytes;
    /// <summary>备份与目标同路径但大小不同的文件数（通常是迁移后程序更新写入）。</summary>
    public long ChangedFiles { get; init; }
    public long SkippedReparsePoints { get; init; }
    public long UnreadableDirectories { get; init; }
    public bool TargetMissing { get; init; }
    public bool Partial { get; init; }
    public string? PartialReason { get; init; }
    public TimeSpan Elapsed { get; init; }
    /// <summary>顶层行（按"仅在备份"字节降序），每行含第二层子行。</summary>
    public IReadOnlyList<DiffRow> Rows { get; init; } = Array.Empty<DiffRow>();

    /// <summary>整体判断：备份多出来的内容是否都属于可安全删除的类别。</summary>
    public bool LooksSafe => !Partial && !TargetMissing && OnlyInBackupNeedsConfirmBytes <= 0;

    public string Verdict
    {
        get
        {
            if (TargetMissing) return "结论：目标目录不存在，备份可能是唯一副本，不要删除。";
            var prefix = Partial ? $"（对比未完成：{PartialReason}，以下为部分结果）" : "";
            if (OnlyInBackupBytes <= 0)
                return prefix + "结论：备份中没有目标里缺少的文件，可以安全删除备份。";
            if (OnlyInBackupNeedsConfirmBytes <= 0)
                return prefix + $"结论：备份比目标多出的 {SizeFormatter.Format(OnlyInBackupBytes)} 全部是缓存/更新/临时/旧版本文件，可以安全删除备份。";
            return prefix + $"结论：备份比目标多出 {SizeFormatter.Format(OnlyInBackupBytes)}，其中 {SizeFormatter.Format(OnlyInBackupNeedsConfirmBytes)} 不属于缓存/更新类（标为「需确认」），请先确认对应程序正常、这些内容不再需要后再删除。";
        }
    }

    public string Format()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"备份：{BackupPath}");
        sb.AppendLine($"目标：{TargetPath}");
        sb.AppendLine($"备份合计 {SizeFormatter.Format(BackupBytes)} / {BackupFiles} 个文件；目标合计 {SizeFormatter.Format(TargetBytes)} / {TargetFiles} 个文件");
        sb.AppendLine($"仅在备份中：{SizeFormatter.Format(OnlyInBackupBytes)} / {OnlyInBackupFiles} 个文件" +
                      (ChangedFiles > 0 ? $"；两边大小不同的文件 {ChangedFiles} 个（多为迁移后程序更新）" : ""));
        if (SkippedReparsePoints > 0 || UnreadableDirectories > 0)
            sb.AppendLine($"已跳过联接/符号链接 {SkippedReparsePoints} 个，无法读取的目录 {UnreadableDirectories} 个");
        sb.AppendLine(Verdict);
        sb.AppendLine(new string('-', 72));
        sb.AppendLine("仅在备份中  |  备份  |  目标  |  判断  |  文件夹");
        foreach (var r in Rows)
        {
            AppendRow(sb, r, "");
            foreach (var c in r.Children.Where(c => c.OnlyInBackupBytes > 0 || c.OnlyInBackupFiles > 0).Take(12))
                AppendRow(sb, c, "    └ ");
        }
        sb.AppendLine(new string('-', 72));
        sb.AppendLine("说明：「缓存/更新，可安全删除」指 update/cache/temp/download/log/crash/installer/package 等目录；");
        sb.AppendLine("「旧版本」指程序升级后在目标里已被新版本目录取代的旧版本号目录；其余标为「需确认」。");
        sb.AppendLine($"用时 {Elapsed.TotalSeconds:F1} 秒。");
        return sb.ToString();
    }

    private static void AppendRow(StringBuilder sb, DiffRow r, string indent)
    {
        var only = r.OnlyInBackupFiles > 0 || r.OnlyInBackupBytes > 0
            ? $"{SizeFormatter.Format(r.OnlyInBackupBytes)} ({r.OnlyInBackupFiles} 个)"
            : "无";
        var target = r.ExistsInTarget ? $"{SizeFormatter.Format(r.TargetBytes)}/{r.TargetFiles}" : "目标中不存在";
        sb.AppendLine($"{indent}{only}  |  {SizeFormatter.Format(r.BackupBytes)}/{r.BackupFiles}  |  {target}  |  {BackupDiffAnalyzer.CategoryText(r.Category)}  |  {r.RelativePath}");
    }
}

public sealed record BackupDiffOptions
{
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>两边合计最多枚举的条目数，超过即停止并报告部分结果。</summary>
    public long MaxEntries { get; init; } = 2_000_000;
}

/// <summary>
/// 对比迁移备份目录与迁移目标目录：按第一、二层子目录统计两边大小/文件数和"仅在备份中"的内容，
/// 并按目录名把差异分为「缓存/更新，可安全删除」「旧版本」「需确认」。只读，不修改任何文件；不跟随联接。
/// </summary>
public sealed class BackupDiffAnalyzer(IDiffFileSystem fs, Func<TimeSpan>? elapsed = null)
{
    public const string RootFilesName = "(根目录下的文件)";

    private static readonly HashSet<string> CacheExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "update", "updates", "updater", "upgrade", "upgrades", "autoupdate", "cache", "caches", "temp", "tmp", "temporary",
        "download", "downloads", "log", "logs", "installer", "installers", "dump", "dumps",
        "minidump", "crashpad", "patch", "patches",
    };
    private static readonly string[] CachePrefixes = { "crash", "package", "update", "upgrade", "download", "log_", "logs_" };
    private static readonly string[] CacheSuffixes = { "cache", "caches", "_temp", "_tmp", ".tmp", "logs", "_log", "updates", "update", "dumps" };

    /// <summary>目录名是否属于缓存/更新/临时类。</summary>
    public static bool IsCacheLikeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim();
        if (CacheExact.Contains(n)) return true;
        foreach (var p in CachePrefixes) if (n.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var s in CacheSuffixes) if (n.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>形如 12.1.0.29161 / 1.2.3 / v2.0 的版本号目录名。</summary>
    public static bool IsVersionLikeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim();
        if (n.StartsWith('v') || n.StartsWith('V')) n = n[1..];
        var parts = n.Split('.');
        if (parts.Length < 2 || parts.Length > 5) return false;
        return parts.All(p => p.Length is > 0 and <= 9 && p.All(char.IsAsciiDigit));
    }

    public static string CategoryText(DiffCategory c) => c switch
    {
        DiffCategory.NoDifference => "无差异",
        DiffCategory.CacheOrUpdate => "缓存/更新，可安全删除",
        DiffCategory.OldVersion => "旧版本（已被新版本取代），可安全删除",
        _ => "需确认",
    };

    private sealed class Walk
    {
        public readonly Dictionary<string, long> Files = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Dirs = new(StringComparer.OrdinalIgnoreCase);
        public long Reparse;
        public long Unreadable;
    }

    public BackupDiffReport Analyze(string backupPath, string targetPath, BackupDiffOptions? options = null, CancellationToken ct = default)
    {
        options ??= new BackupDiffOptions();
        var sw = Stopwatch.StartNew();
        Func<TimeSpan> clock = elapsed ?? (() => sw.Elapsed);
        long entries = 0;
        string? partialReason = null;

        bool Budget()
        {
            if (partialReason != null) return false;
            if (ct.IsCancellationRequested) { partialReason = "已取消"; return false; }
            if (clock() > options.TimeBudget) { partialReason = $"超过时间上限 {options.TimeBudget.TotalSeconds:F0} 秒"; return false; }
            if (entries > options.MaxEntries) { partialReason = $"超过条目上限 {options.MaxEntries}"; return false; }
            return true;
        }

        Walk WalkTree(string root)
        {
            var w = new Walk();
            if (!fs.DirectoryExists(root)) return w;
            var stack = new Stack<(string Full, string Rel)>();
            stack.Push((root, ""));
            while (stack.Count > 0)
            {
                if (!Budget()) break;
                var (full, rel) = stack.Pop();
                List<FsEntry> children;
                try { children = fs.Enumerate(full).ToList(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    w.Unreadable++;
                    continue;
                }
                foreach (var e in children)
                {
                    entries++;
                    var r = rel.Length == 0 ? e.Name : rel + "\\" + e.Name;
                    if (e.IsReparsePoint) { w.Reparse++; continue; }
                    if (e.IsDirectory) { w.Dirs.Add(r); stack.Push((e.FullPath, r)); }
                    else w.Files[r] = e.Length;
                }
            }
            return w;
        }

        var targetMissing = !fs.DirectoryExists(targetPath);
        var b = WalkTree(backupPath);
        var t = targetMissing ? new Walk() : WalkTree(targetPath);
        var partial = partialReason != null;

        var top = new Dictionary<string, DiffRow>(StringComparer.OrdinalIgnoreCase);
        DiffRow Top(string name) => top.TryGetValue(name, out var row) ? row : top[name] = new DiffRow
        {
            Level = 1, Name = name, RelativePath = name,
        };
        DiffRow? Second(DiffRow parent, string name)
        {
            var rel = parent.RelativePath + "\\" + name;
            var row = parent.Children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (row is null) { row = new DiffRow { Level = 2, Name = name, RelativePath = rel }; parent.Children.Add(row); }
            return row;
        }

        static (string? L1, string? L2) Segments(string rel)
        {
            var parts = rel.Split('\\');
            if (parts.Length == 1) return (null, null);           // 根下文件
            if (parts.Length == 2) return (parts[0], null);        // 顶层目录下的文件
            return (parts[0], parts[1]);
        }

        // 预先建立目录行（包括空目录），便于显示"目标中不存在"
        foreach (var d in b.Dirs)
        {
            var parts = d.Split('\\');
            var r1 = Top(parts[0]);
            if (parts.Length >= 2) Second(r1, parts[1]);
        }

        // 旧版本判断：某层里备份有版本号目录 X，目标中没有 X，但目标同层存在其他版本号目录
        static (string Parent, string Name) SplitRel(string rel)
        {
            var i = rel.LastIndexOf('\\');
            return i < 0 ? ("", rel) : (rel[..i], rel[(i + 1)..]);
        }
        var targetVersionParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var td in t.Dirs)
        {
            var (tp, tn) = SplitRel(td);
            if (IsVersionLikeName(tn)) targetVersionParents.Add(tp);
        }
        bool IsSupersededVersion(string relDir)
        {
            var (parent, name) = SplitRel(relDir);
            return IsVersionLikeName(name) && !t.Dirs.Contains(relDir) && targetVersionParents.Contains(parent);
        }

        var supersededCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool FileIsSafe(string rel)
        {
            var parts = rel.Split('\\');
            var prefix = "";
            for (int i = 0; i < parts.Length - 1; i++)
            {
                prefix = i == 0 ? parts[0] : prefix + "\\" + parts[i];
                if (IsCacheLikeName(parts[i])) return true;
                if (!supersededCache.TryGetValue(prefix, out var sup)) supersededCache[prefix] = sup = IsSupersededVersion(prefix);
                if (sup) return true;
            }
            // 根/目录下的 *.log、*.tmp、*.dmp 文件
            var ext = Path.GetExtension(parts[^1]);
            return ext.Equals(".log", StringComparison.OrdinalIgnoreCase) || ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dmp", StringComparison.OrdinalIgnoreCase) || ext.Equals(".old", StringComparison.OrdinalIgnoreCase);
        }

        long onlyBytes = 0, onlyFiles = 0, onlySafe = 0, changed = 0;
        foreach (var (rel, len) in b.Files)
        {
            var (l1, l2) = Segments(rel);
            var r1 = Top(l1 ?? RootFilesName);
            var r2 = l2 is null ? null : Second(r1, l2);
            r1.BackupBytes += len; r1.BackupFiles++;
            if (r2 != null) { r2.BackupBytes += len; r2.BackupFiles++; }

            if (t.Files.TryGetValue(rel, out var tl))
            {
                if (tl != len) changed++;
                continue;
            }
            var safe = FileIsSafe(rel);
            onlyBytes += len; onlyFiles++;
            if (safe) onlySafe += len;
            r1.OnlyInBackupBytes += len; r1.OnlyInBackupFiles++;
            if (safe) r1.OnlyInBackupSafeBytes += len;
            if (r2 != null)
            {
                r2.OnlyInBackupBytes += len; r2.OnlyInBackupFiles++;
                if (safe) r2.OnlyInBackupSafeBytes += len;
            }
        }

        foreach (var (rel, len) in t.Files)
        {
            var (l1, l2) = Segments(rel);
            var key = l1 ?? RootFilesName;
            // 只统计备份里也有的顶层/二层行；目标独有的目录不影响能否删除备份
            if (!top.TryGetValue(key, out var r1)) continue;
            r1.TargetBytes += len; r1.TargetFiles++;
            if (l2 != null && r1.Children.FirstOrDefault(c => string.Equals(c.Name, l2, StringComparison.OrdinalIgnoreCase)) is { } r2)
            {
                r2.TargetBytes += len; r2.TargetFiles++;
            }
        }

        foreach (var r1 in top.Values)
        {
            r1.ExistsInTarget = r1.Name == RootFilesName ? !targetMissing : t.Dirs.Contains(r1.RelativePath);
            r1.Category = Classify(r1, IsCacheLikeName(r1.Name), r1.Name != RootFilesName && IsSupersededVersion(r1.RelativePath));
            foreach (var r2 in r1.Children)
            {
                r2.ExistsInTarget = t.Dirs.Contains(r2.RelativePath);
                var parentOld = r1.Name != RootFilesName && IsSupersededVersion(r1.RelativePath);
                r2.Category = Classify(r2, IsCacheLikeName(r1.Name) || IsCacheLikeName(r2.Name), parentOld || IsSupersededVersion(r2.RelativePath));
            }
            r1.Children.Sort(RowOrder);
        }

        var rows = top.Values.ToList();
        rows.Sort(RowOrder);
        return new BackupDiffReport
        {
            BackupPath = backupPath,
            TargetPath = targetPath,
            BackupBytes = b.Files.Values.Sum(),
            BackupFiles = b.Files.Count,
            TargetBytes = t.Files.Values.Sum(),
            TargetFiles = t.Files.Count,
            OnlyInBackupBytes = onlyBytes,
            OnlyInBackupFiles = onlyFiles,
            OnlyInBackupSafeBytes = onlySafe,
            ChangedFiles = changed,
            SkippedReparsePoints = b.Reparse + t.Reparse,
            UnreadableDirectories = b.Unreadable + t.Unreadable,
            TargetMissing = targetMissing,
            Partial = partial,
            PartialReason = partialReason,
            Elapsed = clock(),
            Rows = rows,
        };
    }

    private static DiffCategory Classify(DiffRow r, bool cacheName, bool superseded)
    {
        if (r.OnlyInBackupFiles == 0 && r.OnlyInBackupBytes == 0) return DiffCategory.NoDifference;
        if (cacheName) return DiffCategory.CacheOrUpdate;
        if (superseded) return DiffCategory.OldVersion;
        // 名称不像缓存，但多出来的内容全部位于更深层的缓存/旧版本目录中
        if (r.OnlyInBackupSafeBytes >= r.OnlyInBackupBytes) return DiffCategory.CacheOrUpdate;
        return DiffCategory.NeedsConfirm;
    }

    private static int RowOrder(DiffRow a, DiffRow b)
    {
        var c = b.OnlyInBackupBytes.CompareTo(a.OnlyInBackupBytes);
        if (c != 0) return c;
        c = b.OnlyInBackupFiles.CompareTo(a.OnlyInBackupFiles);
        if (c != 0) return c;
        c = b.BackupBytes.CompareTo(a.BackupBytes);
        return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    }
}
