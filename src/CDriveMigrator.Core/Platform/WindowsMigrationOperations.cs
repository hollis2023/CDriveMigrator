using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;
using System.Runtime.Versioning;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Platform;

/// <summary>
/// Windows 上的真实实现：
/// - 复制：系统自带 robocopy.exe（绝对路径，%SystemRoot%\System32）；
/// - 联接：系统自带 cmd.exe 的 mklink /J（公开、可审计的标准做法）；
/// - 占用检测：进程映像路径 + 抽样独占试开 + Restart Manager（有总体时限；RM 在工作线程上限时约 20 秒）。
///   改名遇拒绝访问时由 <see cref="HandleScanner"/> 按需做深度查找。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMigrationOperations : IMigrationOperations
{
    private readonly ILog _log;
    private readonly ProcessOccupancyDetector _occupancy;
    private static readonly string System32 = Environment.SystemDirectory;

    public WindowsMigrationOperations(ILog? log = null, OccupancyDetectOptions? occupancyOptions = null)
    {
        _log = log ?? NullLog.Instance;
        _occupancy = new ProcessOccupancyDetector(new WindowsProcessOccupancySource(), _log, occupancyOptions);
    }

    public bool DirectoryExists(string path) => Directory.Exists(path);
    public bool IsReparsePoint(string path) => Scanning.DirectorySizer.IsReparsePoint(path);

    public IReadOnlyList<string> ListChildDirectories(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return Array.Empty<string>();
            return Directory.GetDirectories(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _log.Warn($"枚举子目录失败（{path}）：{ex.Message}");
            return Array.Empty<string>();
        }
    }

    public Models.DirectoryStats MeasureDirectory(string path, CancellationToken ct = default)
        => Scanning.DirectorySizer.Measure(path, ct: ct);

    public bool IsDirectoryEmpty(string path)
    {
        try { return !Directory.EnumerateFileSystemEntries(path).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public long GetFreeBytes(string path)
    {
        var root = WinPath.GetDriveRoot(path) ?? throw new ArgumentException("路径缺少盘符", nameof(path));
        return new DriveInfo(root).AvailableFreeSpace;
    }

    // ---------------- 进程 ----------------

    public IReadOnlyList<ProcessRef> FindProcessesUsing(string directory, CancellationToken ct = default)
        => _occupancy.Find(directory, ct);

    public IReadOnlyList<ProcessRef> CloseProcesses(IReadOnlyList<ProcessRef> processes, bool force, TimeSpan timeout)
    {
        var alive = new List<ProcessRef>();
        foreach (var pr in processes)
        {
            try
            {
                using var p = Process.GetProcessById(pr.Pid);
                if (KnownAppProcesses.IsCriticalSystemProcess(pr.Name))
                {
                    _log.Warn($"跳过关键系统进程 {pr.Name}({pr.Pid})（不可关闭）");
                    alive.Add(pr);
                    continue;
                }
                _log.Info($"请求关闭进程 {pr.Name}({pr.Pid})");
                // 礼貌关闭（explorer 只关窗口，绝不 Kill）
                p.CloseMainWindow();
                if (!p.WaitForExit((int)timeout.TotalMilliseconds))
                {
                    if (force && !KnownAppProcesses.IsProtectedFromKill(pr.Name))
                    {
                        _log.Warn($"进程 {pr.Name}({pr.Pid}) 未响应，按用户授权强制结束整棵进程树");
                        p.Kill(entireProcessTree: true);
                        if (!p.WaitForExit(10_000)) alive.Add(pr);
                    }
                    else
                    {
                        if (force && KnownAppProcesses.IsProtectedFromKill(pr.Name))
                            _log.Warn($"跳过强制结束受保护进程 {pr.Name}({pr.Pid})（explorer/Defender/系统组件）");
                        alive.Add(pr);
                    }
                }
            }
            catch (ArgumentException) { /* 已退出 */ }
            catch (Exception ex)
            {
                _log.Warn($"关闭进程 {pr.Name}({pr.Pid}) 失败：{ex.Message}");
                alive.Add(pr);
            }
        }
        return alive;
    }

    public IReadOnlyList<ServiceRef> FindRelatedServices(string directory)
    {
        var patterns = KnownAppServices.PatternsFor(directory);
        var imageFrags = KnownAppServices.ImagePathFragmentsFor(directory);
        if (patterns.Count == 0 && imageFrags.Count == 0) return Array.Empty<ServiceRef>();
        var list = new List<ServiceRef>();
        try
        {
            foreach (var sc in ServiceController.GetServices())
            {
                using (sc)
                {
                    try
                    {
                        var image = ReadServiceImagePath(sc.ServiceName);
                        if (!KnownAppServices.Matches(sc.ServiceName, sc.DisplayName, patterns, image, imageFrags)) continue;
                        list.Add(new ServiceRef(sc.ServiceName, sc.DisplayName, sc.Status.ToString()));
                    }
                    catch (Exception ex)
                    {
                        _log.Warn($"读取服务信息失败：{ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn("枚举 Windows 服务失败：" + ex.Message);
        }
        return list;
    }

    public IReadOnlyList<ServiceRef> FindServicesByPids(IReadOnlyList<int> pids)
    {
        if (pids.Count == 0) return Array.Empty<ServiceRef>();
        var set = pids.ToHashSet();
        try
        {
            return NativeMethods.EnumerateWin32ServicesWithPid()
                .Where(s => set.Contains(s.Pid) && !s.IsSharedHost)
                .Select(s => new ServiceRef(s.ServiceName, s.DisplayName, s.Status, s.Pid))
                .ToList();
        }
        catch (Exception ex)
        {
            _log.Warn("按 PID 枚举 Windows 服务失败：" + ex.Message);
            return Array.Empty<ServiceRef>();
        }
    }

    private static string? ReadServiceImagePath(string serviceName)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName, writable: false);
            return k?.GetValue("ImagePath") as string;
        }
        catch
        {
            return null;
        }
    }

        public IReadOnlyList<ServiceRef> StopServices(IReadOnlyList<ServiceRef> services, TimeSpan timeout)
    {
        var stopped = new List<ServiceRef>();
        foreach (var s in services)
        {
            try
            {
                using var sc = new ServiceController(s.ServiceName);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped || sc.Status == ServiceControllerStatus.StopPending)
                {
                    if (sc.Status == ServiceControllerStatus.StopPending)
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                    continue;
                }
                if (sc.Status != ServiceControllerStatus.Running && sc.Status != ServiceControllerStatus.StartPending &&
                    sc.Status != ServiceControllerStatus.PausePending && sc.Status != ServiceControllerStatus.ContinuePending &&
                    sc.Status != ServiceControllerStatus.Paused)
                    continue;
                _log.Info($"临时停止服务 {sc.DisplayName}({sc.ServiceName})，结束后将尝试恢复（不改启动类型）");
                if (sc.Status == ServiceControllerStatus.Paused)
                    sc.Continue(); // 先恢复再停，避免个别服务卡在暂停
                if (sc.CanStop)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                    stopped.Add(new ServiceRef(sc.ServiceName, sc.DisplayName, "Stopped"));
                }
                else _log.Warn($"服务 {sc.ServiceName} 不允许停止（CanStop=false）");
            }
            catch (Exception ex)
            {
                _log.Warn($"停止服务 {s.ServiceName} 失败：{ex.Message}");
            }
        }
        return stopped;
    }

    public void StartServices(IReadOnlyList<ServiceRef> services, TimeSpan timeout)
    {
        foreach (var s in services)
        {
            try
            {
                using var sc = new ServiceController(s.ServiceName);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Running || sc.Status == ServiceControllerStatus.StartPending)
                {
                    if (sc.Status == ServiceControllerStatus.StartPending)
                        sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    continue;
                }
                _log.Info($"恢复服务 {sc.DisplayName}({sc.ServiceName})");
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
            }
            catch (Exception ex)
            {
                _log.Warn($"启动服务 {s.ServiceName} 失败：{ex.Message}");
                throw; // 让引擎记日志且不掩盖；引擎 catch 后只 Warn
            }
        }
    }

    // ---------------- 清单 / 复制 / 校验 ----------------

    public FileManifest BuildManifest(string directory, CancellationToken ct)
    {
        var files = new List<ManifestEntry>();
        var dirs = new List<string>();
        int reparse = 0, drivers = 0, inaccessible = 0;
        var root = Path.GetFullPath(directory).TrimEnd('\\');
        var stack = new Stack<string>();
        stack.Push(root);
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 };
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            try
            {
                foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opts))
                {
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { reparse++; continue; }
                    var rel = info.FullName[(root.Length + 1)..];
                    if (info is DirectoryInfo) { dirs.Add(rel); stack.Push(info.FullName); }
                    else if (info is FileInfo fi)
                    {
                        files.Add(new ManifestEntry(rel, fi.Length, fi.LastWriteTimeUtc));
                        if (fi.Extension.Equals(".sys", StringComparison.OrdinalIgnoreCase)) drivers++;
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                inaccessible++;
                _log.Warn($"无法读取 {dir}：{ex.Message}");
            }
        }
        return new FileManifest { RootPath = root, Files = files, Directories = dirs, SkippedReparsePoints = reparse, DriverFiles = drivers, Inaccessible = inaccessible };
    }

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public CopyResult CopyTree(string source, string target, int threads, string? logFile, CancellationToken ct)
    {
        var flags = new[] { "/E", "/COPY:DATS", "/DCOPY:DAT", "/XJ", "/R:1", "/W:1", "/NP", "/NFL", "/NDL", $"/MT:{Math.Clamp(threads, 1, 32)}" };
        return RunRobocopy(source, target, Array.Empty<string>(), flags, logFile, ct);
    }

    public IReadOnlyDictionary<string, long> ListFiles(string directory, CancellationToken ct)
    {
        var root = Path.GetFullPath(directory).TrimEnd('\\');
        var dict = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", opts))
        {
            ct.ThrowIfCancellationRequested();
            dict[f.FullName[(root.Length + 1)..]] = f.Length;
        }
        return dict;
    }

    public FileStamp? GetFileStamp(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            fi.Refresh();
            return fi.Exists ? new FileStamp(fi.Length, fi.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public CopyResult CopyFiles(string sourceRoot, string targetRoot, IReadOnlyList<string> relativePaths, string? logFile, CancellationToken ct)
    {
        // 按所在子目录分组，每组调用一次 robocopy <源子目录> <目标子目录> 文件名...；/IS /IT 强制覆盖"看起来相同"的文件
        int worst = 0;
        var details = new List<string>();
        foreach (var group in relativePaths.GroupBy(r => Path.GetDirectoryName(r) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            foreach (var chunk in group.Chunk(50))
            {
                ct.ThrowIfCancellationRequested();
                var srcDir = group.Key.Length == 0 ? sourceRoot : Path.Combine(sourceRoot, group.Key);
                var dstDir = group.Key.Length == 0 ? targetRoot : Path.Combine(targetRoot, group.Key);
                var names = chunk.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList();
                if (!Directory.Exists(srcDir)) continue; // 源中整个子目录已被应用删除，由校验逻辑处理
                var r = RunRobocopy(srcDir, dstDir, names, new[] { "/IS", "/IT", "/COPY:DATS", "/R:2", "/W:1", "/NP" }, logFile, ct);
                worst = Math.Max(worst, r.ExitCode);
                if (!r.Success) details.Add($"{group.Key}: {r.Detail}");
            }
        }
        var ok = worst < 8;
        return new CopyResult(ok, worst, ok ? $"定点补拷 {relativePaths.Count} 个文件完成" : string.Join("; ", details));
    }

    private CopyResult RunRobocopy(string src, string dst, IEnumerable<string> extraPositional, IEnumerable<string> flags, string? logFile, CancellationToken ct)
    {
        var oem = RobocopyLog.GetOemEncoding();
        var psi = new ProcessStartInfo(Path.Combine(System32, "robocopy.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = oem,
            StandardErrorEncoding = oem,
        };
        psi.ArgumentList.Add(src.TrimEnd('\\'));
        psi.ArgumentList.Add(dst.TrimEnd('\\'));
        foreach (var a in extraPositional) psi.ArgumentList.Add(a);
        foreach (var a in flags) psi.ArgumentList.Add(a);
        if (logFile != null) psi.ArgumentList.Add("/UNILOG+:" + logFile);
        _log.Info("执行：robocopy " + string.Join(' ', psi.ArgumentList.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 robocopy");
        using var reg = ct.Register(() => { try { p.Kill(); } catch { } });
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        ct.ThrowIfCancellationRequested();
        var tail = string.Join(Environment.NewLine, (o.Result + e.Result).Split('\n').TakeLast(12)).Trim();
        var ok = p.ExitCode < 8;
        if (ok) return new CopyResult(true, p.ExitCode, $"robocopy 完成（退出码 {p.ExitCode}）");
        var failures = RobocopyLog.ParseUnilogFile(logFile);
        return new CopyResult(false, p.ExitCode, RobocopyLog.FormatFailure(p.ExitCode, failures, tail));
    }

    public void ClearReadOnlyAttributes(string directory)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root)) return;
        try
        {
            var di = new DirectoryInfo(root);
            if ((di.Attributes & FileAttributes.ReadOnly) != 0)
                di.Attributes &= ~FileAttributes.ReadOnly;
        }
        catch (Exception ex) { _log.Warn($"清除目录只读属性失败 {root}：{ex.Message}"); }

        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var info in new DirectoryInfo(root).EnumerateFileSystemInfos("*", opts))
            {
                try
                {
                    if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                        info.Attributes &= ~FileAttributes.ReadOnly;
                }
                catch { /* 单个条目失败忽略 */ }
            }
        }
        catch (Exception ex) { _log.Warn($"遍历清除只读属性时出错：{ex.Message}"); }
    }

    public void MoveDirectory(string from, string to) => Directory.Move(from, to);

    // ---------------- 联接 ----------------

    public void CreateJunction(string linkPath, string targetPath)
    {
        if (WinPath.ContainsUnsafeShellChars(linkPath) || WinPath.ContainsUnsafeShellChars(targetPath))
            throw new StepFailedException("路径包含不安全字符，拒绝调用 mklink");
        if (Directory.Exists(linkPath) || File.Exists(linkPath))
            throw new StepFailedException("联接路径已存在：" + linkPath);

        var psi = new ProcessStartInfo(Path.Combine(System32, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // /d 不执行 AutoRun；/c 执行后退出
            Arguments = $"/d /c mklink /J \"{linkPath.TrimEnd('\\')}\" \"{targetPath.TrimEnd('\\')}\"",
        };
        _log.Info($"执行：mklink /J \"{linkPath}\" \"{targetPath}\"");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 cmd.exe");
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new StepFailedException($"mklink 失败（{p.ExitCode}）：{output.Trim()}");
    }

    public string? GetJunctionTarget(string linkPath)
    {
        try
        {
            var di = new DirectoryInfo(linkPath);
            if (!di.Exists || (di.Attributes & FileAttributes.ReparsePoint) == 0) return null;
            return di.LinkTarget is { } t ? WinPath.Normalize(t) : null;
        }
        catch (IOException) { return null; }
    }

    public void RemoveJunction(string linkPath)
    {
        var di = new DirectoryInfo(linkPath);
        if (!di.Exists) return;
        if ((di.Attributes & FileAttributes.ReparsePoint) == 0)
            throw new StepFailedException("拒绝删除：该路径不是联接，而是真实目录 " + linkPath);
        // 对联接调用非递归删除只会移除联接本身
        Directory.Delete(linkPath, recursive: false);
    }

    public void DeleteTree(string path)
    {
        var full = WinPath.Normalize(path);
        if (WinPath.IsDriveRoot(full) || full.Count(c => c == '\\') < 2)
            throw new StepFailedException("拒绝删除过浅的路径：" + full);
        var di = new DirectoryInfo(full);
        if (!di.Exists) return;
        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) { Directory.Delete(full, false); return; }
        DeleteRecursive(di);
    }

    private static void DeleteRecursive(DirectoryInfo dir)
    {
        foreach (var info in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                // 内部链接：只删链接本身，不跟随
                if (info is DirectoryInfo) Directory.Delete(info.FullName, false); else File.Delete(info.FullName);
                continue;
            }
            if (info is DirectoryInfo sub) DeleteRecursive(sub);
            else
            {
                if ((info.Attributes & FileAttributes.ReadOnly) != 0) info.Attributes &= ~FileAttributes.ReadOnly;
                info.Delete();
            }
        }
        if ((dir.Attributes & FileAttributes.ReadOnly) != 0) dir.Attributes &= ~FileAttributes.ReadOnly;
        dir.Delete(false);
    }

    public SmokeResult SmokeTest(string linkPath, string expectedTarget, FileManifest manifest)
    {
        var t = GetJunctionTarget(linkPath);
        if (t is null || !WinPath.EqualsPath(t, expectedTarget)) return new SmokeResult(false, "联接未指向目标");
        try
        {
            var count = Directory.EnumerateFileSystemEntries(linkPath).Take(50).Count();
            if (count == 0 && manifest.Files.Count > 0) return new SmokeResult(false, "通过联接看不到任何文件");
            // 通过联接读取若干文件的首字节
            foreach (var f in manifest.Files.Where(f => f.Length > 0).Take(5))
            {
                using var fs = new FileStream(Path.Combine(linkPath, f.RelativePath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.ReadByte();
            }
            // 写入并删除一个探测文件，确认可写
            var probe = Path.Combine(linkPath, $".cdm-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return new SmokeResult(true, $"通过联接可访问（顶层 {count} 项，读写正常）");
        }
        catch (Exception ex)
        {
            return new SmokeResult(false, ex.Message);
        }
    }
}
