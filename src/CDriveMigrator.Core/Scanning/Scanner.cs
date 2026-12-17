using System.Collections.Concurrent;
using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Risk;

namespace CDriveMigrator.Core.Scanning;

public sealed record ScanOptions
{
    /// <summary>小于该大小的目录不列出（注册表程序项除外）。</summary>
    public long MinBytes { get; init; } = 200L * 1024 * 1024;
    public bool IncludeProgramFiles { get; init; } = true;
    public bool IncludeAppData { get; init; } = true;
    public bool IncludeProgramData { get; init; } = true;
    public bool IncludeUserProfile { get; init; } = true;
    public bool IncludeInstalledPrograms { get; init; } = true;
    public int MaxParallelism { get; init; } = 4;
}

public sealed record ScanProgress(int Done, int Total, string CurrentPath);

/// <summary>扫描 C 盘常见大目录与已安装程序，并给出风险等级。只读，不修改任何文件。</summary>
public sealed class Scanner
{
    private readonly KnownRoots _roots;
    private readonly RiskRuleEngine _rules;
    private readonly IInstalledProgramSource _programs;

    public Scanner(KnownRoots roots, RiskRuleEngine rules, IInstalledProgramSource? programs = null)
    {
        _roots = roots;
        _rules = rules;
        _programs = programs ?? EmptyInstalledProgramSource.Instance;
    }

    public IReadOnlyList<(string Path, ScanItemKind Kind)> EnumerateCandidates(ScanOptions options)
    {
        var list = new List<(string, ScanItemKind)>();
        var backups = new List<(string, ScanItemKind)>();
        void Children(string parent, ScanItemKind kind, Func<string, bool>? filter = null)
        {
            try
            {
                if (!Directory.Exists(parent)) return;
                foreach (var d in Directory.EnumerateDirectories(parent))
                {
                    if (CdmBackup.IsBackupDirectory(d)) { backups.Add((d, kind)); continue; }
                    if (filter == null || filter(Path.GetFileName(d))) list.Add((d, kind));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }

        if (options.IncludeProgramFiles)
        {
            Children(_roots.ProgramFiles, ScanItemKind.ProgramFilesFolder);
            if (!WinPath.EqualsPath(_roots.ProgramFiles, _roots.ProgramFilesX86))
                Children(_roots.ProgramFilesX86, ScanItemKind.ProgramFilesFolder);
        }
        if (options.IncludeAppData)
        {
            Children(_roots.LocalAppData, ScanItemKind.AppDataLocalFolder);
            Children(Path.Combine(_roots.LocalAppData, "Programs"), ScanItemKind.AppDataLocalFolder);
            Children(_roots.RoamingAppData, ScanItemKind.AppDataRoamingFolder);
            Children(_roots.LocalLow, ScanItemKind.AppDataLocalFolder);
            foreach (var parent in ChromeCacheParents())
            {
                var candidate = Path.Combine(parent.Path, parent.ChildName);
                if (Directory.Exists(candidate)) list.Add((candidate, ScanItemKind.AppDataLocalFolder));
            }
        }
        if (options.IncludeProgramData)
            Children(_roots.ProgramData, ScanItemKind.ProgramDataFolder);
        if (options.IncludeUserProfile)
        {
            Children(_roots.UserProfile, ScanItemKind.UserProfileFolder, n => n.StartsWith('.'));
            Children(Path.Combine(_roots.UserProfile, "Documents"), ScanItemKind.UserProfileFolder);
            foreach (var (b, rel, _) in RiskKeywords.LowRiskCaches)
            {
                var baseDir = b switch { "local" => _roots.LocalAppData, "roaming" => _roots.RoamingAppData, _ => _roots.UserProfile };
                var full = Path.Combine(baseDir, rel.Replace('\\', Path.DirectorySeparatorChar));
                if (Directory.Exists(full)) list.Add((full, ScanItemKind.UserProfileFolder));
            }
        }

        return list
            .GroupBy(t => WinPath.Normalize(t.Item1), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    public async Task<IReadOnlyList<ScanItem>> ScanAsync(ScanOptions options, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        var candidates = EnumerateCandidates(options).ToList();

        // 注册表已安装程序：按 InstallLocation 合并
        var programsByPath = new Dictionary<string, InstalledProgramInfo>(StringComparer.OrdinalIgnoreCase);
        if (options.IncludeInstalledPrograms)
        {
            foreach (var prog in _programs.GetInstalledPrograms())
            {
                if (string.IsNullOrWhiteSpace(prog.InstallLocation)) continue;
                var loc = WinPath.Normalize(prog.InstallLocation);
                if (!WinPath.IsSameOrUnder(loc, _roots.SystemDrive)) continue;
                programsByPath.TryAdd(loc, prog);
                if (CdmBackup.IsBackupDirectory(loc)) continue;
                if (!candidates.Any(c => WinPath.EqualsPath(c.Path, loc)) && Directory.Exists(prog.InstallLocation))
                    candidates.Add((prog.InstallLocation.TrimEnd('\\'), ScanItemKind.InstalledProgram));
            }
        }

        var results = new ConcurrentBag<ScanItem>();
        int done = 0;
        using var gate = new SemaphoreSlim(Math.Max(1, options.MaxParallelism));
        var tasks = candidates.Select(async c =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (CdmBackup.IsBackupDirectory(c.Path)) return;
                    var isReparse = DirectorySizer.IsReparsePoint(c.Path);
                    var stats = isReparse ? DirectoryStats.Empty : DirectorySizer.Measure(c.Path, ct: ct);
                    programsByPath.TryGetValue(WinPath.Normalize(c.Path), out var prog);
                    if (stats.TotalBytes < options.MinBytes && prog is null && !isReparse) return;
                    var risk = _rules.Assess(c.Path, stats, prog, isReparse);
                    results.Add(new ScanItem
                    {
                        Name = prog?.DisplayName ?? (ChromeCachePaths.Identify(c.Path, _roots) switch
                        {
                            ChromeCacheKind.Http => "Chrome 网页缓存",
                            ChromeCacheKind.Website => "Chrome 网站缓存（Service Worker）",
                            _ => Path.GetFileName(c.Path.TrimEnd('\\', '/')),
                        }),
                        Path = c.Path,
                        Kind = prog != null ? ScanItemKind.InstalledProgram : c.Kind,
                        Stats = stats,
                        Risk = risk,
                        Program = prog,
                        IsReparsePoint = isReparse,
                    });
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
                progress?.Report(new ScanProgress(Interlocked.Increment(ref done), candidates.Count, c.Path));
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        return results.OrderByDescending(r => r.Stats.TotalBytes).ToList();
    }

    public string? FindChromeUserDataLink()
    {
        var userData = ChromeCachePaths.UserData(_roots);
        return DirectorySizer.IsReparsePoint(userData)
            ? userData
            : ChromeCachePaths.FindLinkedParent(userData, DirectorySizer.IsReparsePoint);
    }

    private IReadOnlyList<(string Path, string ChildName)> ChromeCacheParents()
    {
        var result = new List<(string, string)>();
        var userData = ChromeCachePaths.UserData(_roots);
        try
        {
            if (FindChromeUserDataLink() is not null || !Directory.Exists(userData)) return result;
            foreach (var profile in Directory.EnumerateDirectories(userData))
            {
                if (!ChromeCachePaths.IsProfile(WinPath.GetName(profile)) || DirectorySizer.IsReparsePoint(profile)) continue;
                result.Add((profile, "Cache"));
                var serviceWorker = Path.Combine(profile, "Service Worker");
                if (!DirectorySizer.IsReparsePoint(serviceWorker)) result.Add((serviceWorker, "CacheStorage"));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        return result;
    }

    /// <summary>枚举与扫描范围相同的、名称符合 .cdm-backup- 规则的残留备份目录（不计入迁移候选）。</summary>
    public IReadOnlyList<string> EnumerateBackupDirectories(ScanOptions options)
    {
        var backups = new List<string>();
        void Children(string parent)
        {
            try
            {
                if (!Directory.Exists(parent)) return;
                foreach (var d in Directory.EnumerateDirectories(parent))
                    if (CdmBackup.IsBackupDirectory(d)) backups.Add(d);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
        if (options.IncludeProgramFiles)
        {
            Children(_roots.ProgramFiles);
            if (!WinPath.EqualsPath(_roots.ProgramFiles, _roots.ProgramFilesX86))
                Children(_roots.ProgramFilesX86);
        }
        if (options.IncludeAppData)
        {
            Children(_roots.LocalAppData);
            Children(Path.Combine(_roots.LocalAppData, "Programs"));
            Children(_roots.RoamingAppData);
            Children(_roots.LocalLow);
            foreach (var parent in ChromeCacheParents()) Children(parent.Path);
        }
        if (options.IncludeProgramData)
            Children(_roots.ProgramData);
        if (options.IncludeUserProfile)
        {
            Children(_roots.UserProfile);
            Children(Path.Combine(_roots.UserProfile, "Documents"));
        }
        return backups
            .GroupBy(p => WinPath.Normalize(p), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>统计残留备份并做联接/目标/记录校验。getJunction 缺省时尝试读取 DirectoryInfo.LinkTarget。</summary>
    public IReadOnlyList<LeftoverBackup> CollectLeftoverBackups(
        ScanOptions options,
        IEnumerable<MigrationRecord>? records = null,
        Func<string, string?>? getJunction = null,
        Func<string, bool>? pathExists = null,
        Func<string, DirectoryStats>? measure = null,
        CancellationToken ct = default)
    {
        getJunction ??= TryReadJunctionTarget;
        pathExists ??= Directory.Exists;
        measure ??= (p => DirectorySizer.Measure(p, ct: ct));
        var recs = records?.ToList();
        var list = new List<LeftoverBackup>();
        foreach (var path in EnumerateBackupDirectories(options))
        {
            ct.ThrowIfCancellationRequested();
            CdmBackup.TryParse(path, out var original, out _);
            DirectoryStats backupStats = DirectoryStats.Empty;
            try { backupStats = measure(path); } catch { }
            string? junction = null;
            try { junction = getJunction(original); } catch { }
            var rec = CdmBackup.FindRecord(recs, path, original);
            var target = !string.IsNullOrEmpty(junction) ? junction : rec?.TargetPath;
            var targetExists = !string.IsNullOrEmpty(target) && pathExists(target!);
            DirectoryStats? targetStats = null;
            if (targetExists)
            {
                try { targetStats = measure(target!); } catch { }
            }
            list.Add(CdmBackup.Evaluate(path, backupStats, junction, targetExists, targetStats, rec));
        }
        return list.OrderByDescending(b => b.BackupBytes).ToList();
    }

    public static string? TryReadJunctionTarget(string path)
    {
        try
        {
            if (!DirectorySizer.IsReparsePoint(path)) return null;
            return new DirectoryInfo(path).LinkTarget;
        }
        catch { return null; }
    }
}
