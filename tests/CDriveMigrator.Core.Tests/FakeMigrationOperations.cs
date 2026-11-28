using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Tests;

/// <summary>内存中的文件系统模型，用于验证迁移步骤顺序与回滚，不触碰真实磁盘。</summary>
internal sealed class FakeMigrationOperations : IMigrationOperations
{
    private static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;
    public HashSet<string> Dirs { get; } = new(Cmp);
    public Dictionary<string, long> Files { get; } = new(Cmp);
    public Dictionary<string, string> Junctions { get; } = new(Cmp);
    public List<string> Calls { get; } = new();
    public HashSet<string> FailOn { get; } = new(Cmp);
    public List<ProcessRef> Processes { get; } = new();
    public bool ProcessesCloseable { get; set; } = true;
    /// <summary>关闭后回调（可注入新 PID，模拟服务自启）。</summary>
    public Action? AfterCloseProcesses { get; set; }
    /// <summary>与目录相关的服务；Status 为 Running/Stopped。</summary>
    public List<ServiceRef> RelatedServices { get; } = new();
    /// <summary>按 PID 宿主的服务（独立于目录名关联），用于测试「占用进程其实是 Windows 服务」。</summary>
    public List<ServiceRef> ServicesByPid { get; } = new();
    public List<string> ServiceCalls { get; } = new();
    /// <summary>若为 true，只要还有 Running 的 RelatedServices，CloseProcesses 后会再冒出一个新 PID。</summary>
    public bool RespawnWhileServiceRunning { get; set; }
    public int NextRespawnPid { get; set; } = 9000;
    public long FreeBytes { get; set; } = 1L << 40;
    /// <summary>模拟复制时丢失文件（校验应失败）。</summary>
    public bool DropFileDuringCopy { get; set; }
    /// <summary>建完清单后执行（模拟应用在清单与复制之间写入文件）。</summary>
    public Action? AfterManifest { get; set; }
    /// <summary>整体复制后执行（模拟复制期间有程序开始写入/后台进程出现）。</summary>
    public Action? AfterCopyTree { get; set; }
    /// <summary>改名后执行。</summary>
    public Action? AfterMove { get; set; }
    /// <summary>持续被写入的源文件（完整路径）：每次读取其状态时大小 +1，模拟仍在运行的程序。</summary>
    public HashSet<string> ContinuousWriters { get; } = new(Cmp);
    public int CopyFilesCalls { get; private set; }
    /// <summary>下几次 CopyTree 返回失败（退出码 ≥8），用于测试复制失败后的占用清理与重试。</summary>
    public int CopyTreeFailTimesRemaining { get; set; }
    public int CopyTreeFailExitCode { get; set; } = 9;
    public string CopyTreeFailDetail { get; set; } = "日志文件:";
    public string? CopyTreeUnilog { get; set; }
    /// <summary>前 N 次 MoveDirectory 抛出 IOException（Access denied），之后成功。</summary>
    public int MoveFailTimesRemaining { get; set; }
    /// <summary>对这些路径的 MoveDirectory 始终抛出拒绝访问（用于测试子目录回退：只锁顶层）。</summary>
    public HashSet<string> MoveAlwaysFailPaths { get; } = new(Cmp);
    /// <summary>Move 失败时注入的占用进程（模拟改名瞬间才出现的句柄占用）。</summary>
    public ProcessRef? ProcessToAddOnMoveFail { get; set; }
    public int ClearReadOnlyCalls { get; private set; }
    /// <summary>CloseProcesses 时跳过受保护进程名（模拟不杀）。</summary>
    public bool HonorKillProtection { get; set; } = true;
    private readonly Dictionary<string, int> _versions = new(Cmp);

    private static string N(string p) => WinPath.Normalize(p);

    private void Hit(string op)
    {
        Calls.Add(op);
        if (FailOn.Contains(op)) throw new IOException($"模拟 {op} 失败");
    }

    public void AddTree(string root, params (string Rel, long Len)[] files)
    {
        Dirs.Add(N(root));
        foreach (var (rel, len) in files)
        {
            var full = WinPath.Combine(root, rel);
            Files[full] = len;
            var parent = full;
            while (true)
            {
                var idx = parent.LastIndexOf('\\');
                if (idx <= 2) break;
                parent = parent[..idx];
                if (!WinPath.IsStrictlyUnder(parent, root) && !WinPath.EqualsPath(parent, root)) break;
                Dirs.Add(parent);
            }
        }
    }

    private string Resolve(string path)
    {
        var p = N(path);
        foreach (var (link, target) in Junctions)
            if (WinPath.IsSameOrUnder(p, link)) return N(target + p[link.Length..]);
        return p;
    }

    public bool DirectoryExists(string path) => Junctions.ContainsKey(N(path)) || Dirs.Contains(Resolve(path));
    public bool IsReparsePoint(string path) => Junctions.ContainsKey(N(path));
    public bool IsDirectoryEmpty(string path)
    {
        var p = Resolve(path);
        return !Files.Keys.Any(f => WinPath.IsStrictlyUnder(f, p)) && !Dirs.Any(d => WinPath.IsStrictlyUnder(d, p));
    }
    public long GetFreeBytes(string path) => FreeBytes;

    public IReadOnlyList<string> ListChildDirectories(string path)
    {
        var parent = N(path);
        var set = new HashSet<string>(Cmp);
        foreach (var d in Dirs)
            if (IsDirectChild(d, parent)) set.Add(d);
        foreach (var j in Junctions.Keys)
            if (IsDirectChild(j, parent)) set.Add(j);
        return set.OrderBy(s => s, Cmp).ToList();
    }

    private static bool IsDirectChild(string dir, string parent)
    {
        var segs = WinPath.RelativeSegments(dir, parent);
        return segs.Count == 1;
    }

    public DirectoryStats MeasureDirectory(string path, CancellationToken ct = default)
    {
        var root = N(path);
        if (Junctions.ContainsKey(root)) return DirectoryStats.Empty;
        long bytes = 0, files = 0;
        int drivers = 0, exes = 0, reparse = 0;
        var markers = new HashSet<string>(Cmp);
        foreach (var j in Junctions.Keys)
        {
            if (WinPath.IsStrictlyUnder(j, root) || (WinPath.EqualsPath(j, root)))
            {
                if (WinPath.IsStrictlyUnder(j, root)) reparse++;
            }
        }
        bool UnderJunction(string full) =>
            Junctions.Keys.Any(j => WinPath.IsStrictlyUnder(j, root) && WinPath.IsSameOrUnder(full, j));
        foreach (var f in Files)
        {
            if (!WinPath.IsStrictlyUnder(f.Key, root)) continue;
            if (UnderJunction(f.Key)) continue;
            files++;
            bytes += f.Value;
            if (f.Key.EndsWith(".sys", StringComparison.OrdinalIgnoreCase)) drivers++;
            else if (f.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exes++;
        }
        return new DirectoryStats
        {
            TotalBytes = bytes,
            FileCount = files,
            InnerReparsePoints = reparse,
            DriverFiles = drivers,
            ExecutableFiles = exes,
            Markers = markers.ToArray(),
        };
    }

    /// <summary>FindProcessesUsing 人为延迟（用于心跳/时限测试）。</summary>
    public TimeSpan FindProcessesDelay { get; set; }

    public IReadOnlyList<ProcessRef> FindProcessesUsing(string directory, CancellationToken ct = default)
    {
        Calls.Add("FindProcesses");
        if (FindProcessesDelay > TimeSpan.Zero)
        {
            if (ct.CanBeCanceled && ct.WaitHandle.WaitOne(FindProcessesDelay))
                ct.ThrowIfCancellationRequested();
            else if (!ct.CanBeCanceled)
                Thread.Sleep(FindProcessesDelay);
        }
        return Processes.ToList();
    }

    public IReadOnlyList<ProcessRef> CloseProcesses(IReadOnlyList<ProcessRef> processes, bool force, TimeSpan timeout)
    {
        Hit("CloseProcesses" + (force ? ":force" : ":soft"));
        var requested = processes.Select(p => p.Pid).ToHashSet();
        if (ProcessesCloseable)
        {
            Processes.RemoveAll(p => requested.Contains(p.Pid) &&
                !(HonorKillProtection && KnownAppProcesses.IsProtectedFromKill(p.Name)));
        }
        AfterCloseProcesses?.Invoke();
        if (RespawnWhileServiceRunning && RelatedServices.Any(s => s.Status.Equals("Running", StringComparison.OrdinalIgnoreCase)))
        {
            var name = processes.FirstOrDefault()?.Name ?? "wpscloudsvr";
            Processes.Add(new ProcessRef(NextRespawnPid++, name, null, "respawn"));
        }
        return Processes.Where(p => requested.Contains(p.Pid)).ToList();
    }

    public IReadOnlyList<ServiceRef> FindRelatedServices(string directory)
    {
        Calls.Add("FindRelatedServices");
        return RelatedServices.ToList();
    }

    public IReadOnlyList<ServiceRef> FindServicesByPids(IReadOnlyList<int> pids)
    {
        Calls.Add("FindServicesByPids");
        var set = pids.ToHashSet();
        return ServicesByPid.Where(s => s.Pid is int pid && set.Contains(pid)).ToList();
    }

    public IReadOnlyList<ServiceRef> StopServices(IReadOnlyList<ServiceRef> services, TimeSpan timeout)
    {
        Hit("StopServices");
        var stopped = new List<ServiceRef>();
        foreach (var s in services)
        {
            var cur = UpdateServiceStatus(RelatedServices, s.ServiceName, "Stopped")
                      ?? UpdateServiceStatus(ServicesByPid, s.ServiceName, "Stopped");
            if (cur is null) continue;
            if (!stopped.Any(x => x.ServiceName.Equals(cur.ServiceName, StringComparison.OrdinalIgnoreCase)))
                stopped.Add(cur);
            ServiceCalls.Add("Stop:" + cur.ServiceName);
            // 服务停下后，其专用宿主进程随之退出
            var pid = cur.Pid ?? s.Pid;
            if (pid is int p)
                Processes.RemoveAll(pr => pr.Pid == p);
        }
        return stopped;
    }

    public void StartServices(IReadOnlyList<ServiceRef> services, TimeSpan timeout)
    {
        Hit("StartServices");
        foreach (var s in services)
        {
            UpdateServiceStatus(RelatedServices, s.ServiceName, "Running");
            UpdateServiceStatus(ServicesByPid, s.ServiceName, "Running");
            ServiceCalls.Add("Start:" + s.ServiceName);
        }
    }

    private static ServiceRef? UpdateServiceStatus(List<ServiceRef> list, string name, string status)
    {
        var idx = list.FindIndex(x => x.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return null;
        var cur = list[idx];
        if (status == "Stopped" && !cur.Status.Equals("Running", StringComparison.OrdinalIgnoreCase))
            return null;
        list[idx] = cur with { Status = status };
        return list[idx];
    }

    public FileManifest BuildManifest(string directory, CancellationToken ct)
    {
        Hit("BuildManifest");
        var root = Resolve(directory);
        var files = Files.Where(f => WinPath.IsStrictlyUnder(f.Key, root))
            .Select(f => new ManifestEntry(f.Key[(root.Length + 1)..], f.Value, DateTime.UtcNow)).ToList();
        var m = new FileManifest { RootPath = root, Files = files };
        AfterManifest?.Invoke();
        return m;
    }

    public void CreateDirectory(string path) { Hit("CreateDirectory"); Dirs.Add(Resolve(path)); }

    public CopyResult CopyTree(string source, string target, int threads, string? logFile, CancellationToken ct)
    {
        if (CopyTreeFailTimesRemaining > 0)
        {
            CopyTreeFailTimesRemaining--;
            Calls.Add("CopyTree");
            if (!string.IsNullOrEmpty(logFile) && CopyTreeUnilog != null)
            {
                var dir = Path.GetDirectoryName(logFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(logFile, CopyTreeUnilog, System.Text.Encoding.Unicode);
            }
            return new CopyResult(false, CopyTreeFailExitCode, CopyTreeFailDetail);
        }
        Hit("CopyTree");
        var s = Resolve(source);
        var t = Resolve(target);
        bool dropped = false;
        foreach (var d in Dirs.Where(d => WinPath.IsStrictlyUnder(d, s)).ToList()) Dirs.Add(t + d[s.Length..]);
        foreach (var f in Files.Where(f => WinPath.IsStrictlyUnder(f.Key, s)).ToList())
        {
            if (DropFileDuringCopy && !dropped) { dropped = true; continue; }
            Files[t + f.Key[s.Length..]] = f.Value;
        }
        AfterCopyTree?.Invoke();
        return new CopyResult(true, 1, "ok");
    }

    public FileStamp? GetFileStamp(string path)
    {
        var p = Resolve(path);
        if (!Files.ContainsKey(p)) return null;
        if (ContinuousWriters.Contains(p)) { Files[p]++; _versions[p] = _versions.GetValueOrDefault(p) + 1; }
        return new FileStamp(Files[p], new DateTime(2026, 1, 1).AddSeconds(_versions.GetValueOrDefault(p)));
    }

    public CopyResult CopyFiles(string sourceRoot, string targetRoot, IReadOnlyList<string> relativePaths, string? logFile, CancellationToken ct)
    {
        Hit("CopyFiles");
        CopyFilesCalls++;
        foreach (var rel in relativePaths)
        {
            var s = Resolve(WinPath.Combine(sourceRoot, rel));
            var t = Resolve(WinPath.Combine(targetRoot, rel));
            if (Files.TryGetValue(s, out var len)) Files[t] = len;
        }
        return new CopyResult(true, 1, "ok");
    }

    public IReadOnlyDictionary<string, long> ListFiles(string directory, CancellationToken ct)
    {
        var root = Resolve(directory);
        return Files.Where(f => WinPath.IsStrictlyUnder(f.Key, root)).ToDictionary(f => f.Key[(root.Length + 1)..], f => f.Value, Cmp);
    }

    public void ClearReadOnlyAttributes(string directory)
    {
        Hit("ClearReadOnlyAttributes");
        ClearReadOnlyCalls++;
    }

    public void MoveDirectory(string from, string to)
    {
        Hit("MoveDirectory");
        if (MoveAlwaysFailPaths.Contains(N(from)))
            throw new IOException("Access to the path is denied.");
        if (MoveFailTimesRemaining > 0)
        {
            MoveFailTimesRemaining--;
            if (ProcessToAddOnMoveFail is { } pr && !Processes.Any(x => x.Pid == pr.Pid))
                Processes.Add(pr);
            throw new IOException("Access to the path is denied.");
        }
        var f = N(from); var t = N(to);
        if (!Dirs.Contains(f)) throw new DirectoryNotFoundException(f);
        if (Dirs.Contains(t) || Junctions.ContainsKey(t)) throw new IOException("目标已存在");
        foreach (var d in Dirs.Where(d => WinPath.IsSameOrUnder(d, f)).ToList()) { Dirs.Remove(d); Dirs.Add(t + d[f.Length..]); }
        foreach (var file in Files.Where(x => WinPath.IsStrictlyUnder(x.Key, f)).ToList()) { Files.Remove(file.Key); Files[t + file.Key[f.Length..]] = file.Value; }
        AfterMove?.Invoke();
    }

    public void CreateJunction(string linkPath, string targetPath)
    {
        Hit("CreateJunction");
        var l = N(linkPath);
        if (Dirs.Contains(l) || Junctions.ContainsKey(l)) throw new IOException("联接路径已存在");
        Junctions[l] = N(targetPath);
    }

    public string? GetJunctionTarget(string linkPath) => Junctions.TryGetValue(N(linkPath), out var t) ? t : null;

    public void RemoveJunction(string linkPath)
    {
        Hit("RemoveJunction");
        if (!Junctions.Remove(N(linkPath)) && Dirs.Contains(N(linkPath))) throw new IOException("不是联接");
    }

    public void DeleteTree(string path)
    {
        Hit("DeleteTree");
        var p = Resolve(path);
        foreach (var d in Dirs.Where(d => WinPath.IsSameOrUnder(d, p)).ToList()) Dirs.Remove(d);
        foreach (var f in Files.Keys.Where(k => WinPath.IsStrictlyUnder(k, p)).ToList()) Files.Remove(f);
    }

    public SmokeResult SmokeTest(string linkPath, string expectedTarget, FileManifest manifest)
    {
        Calls.Add("SmokeTest");
        if (FailOn.Contains("SmokeTest")) return new SmokeResult(false, "模拟冒烟失败");
        var ok = manifest.Files.All(f => Files.ContainsKey(Resolve(WinPath.Combine(linkPath, f.RelativePath))));
        return new SmokeResult(ok, ok ? "ok" : "通过联接缺文件");
    }
}
