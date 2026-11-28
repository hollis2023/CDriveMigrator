using System.Diagnostics;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Migration;

/// <summary>进程快照（名称已取出，不必再持有 Process 对象）。</summary>
public sealed record ProcessSnapshot(int Pid, string Name);

/// <summary>占用检测枚举到的一个文件。</summary>
public sealed record CandidateFile(string FullPath, string RelativePath, DateTime LastWriteUtc, FileAttributes Attributes);

/// <summary>Restart Manager 返回的锁定进程。</summary>
public sealed record LockingProcess(int Pid, string Name, bool IsService);

/// <summary>Restart Manager 查询结果；超时时 <see cref="TimedOut"/> 为 true，进程列表可能为空或部分。</summary>
public sealed record RestartManagerResult(IReadOnlyList<LockingProcess> Processes, bool TimedOut);

/// <summary>占用检测各阶段的时限与抽样上限（可在测试中缩短）。</summary>
public sealed class OccupancyDetectOptions
{
    public TimeSpan OverallBudget { get; init; } = TimeSpan.FromSeconds(35);
    public TimeSpan RestartManagerTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public int RestartManagerFileLimit { get; init; } = 300;
    public int ProbeFileLimit { get; init; } = 1500;
    public TimeSpan ProbeLogInterval { get; init; } = TimeSpan.FromSeconds(2);
    public int SelfProcessId { get; init; } = Environment.ProcessId;
}

/// <summary>
/// 跳过会触发云盘回水合或无法有效探测的占位/脱机文件。
/// RecallOnOpen = 0x40000，RecallOnDataAccess = 0x400000。
/// </summary>
public static class OccupancyFileFilter
{
    public const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
    /// <summary>打开时不要把远程存储的数据拉回本地（FILE_FLAG_OPEN_NO_RECALL）。</summary>
    public const FileOptions OpenNoRecall = (FileOptions)0x00100000;

    private const FileAttributes CloudOrOffline =
        FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    public static bool ShouldSkip(FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
        if ((attributes & CloudOrOffline) != 0) return true;
        // SparseFile 占位文件通常还带 Offline / Recall / Reparse 标志
        if ((attributes & FileAttributes.SparseFile) != 0 && (attributes & CloudOrOffline) != 0)
            return true;
        return false;
    }
}

/// <summary>占用检测依赖的可替换数据源（真实 Windows 实现与单元测试假实现）。</summary>
public interface IProcessOccupancySource
{
    IReadOnlyList<ProcessSnapshot> GetProcesses();
    string? GetImagePath(int pid);
    /// <summary>单次遍历目录树；实现应跳过无法访问的条目与重解析点。</summary>
    IEnumerable<CandidateFile> EnumerateFiles(string directory);
    /// <summary>以独占方式试开；被占用返回 true。实现应尽量使用不触发云盘回水合的打开标志。</summary>
    bool IsExclusivelyLocked(string path);
    /// <summary>查询 Restart Manager。必须遵守 timeout 并在超时时结束会话、不泄漏。超时返回 <c>TimedOut=true</c>。</summary>
    RestartManagerResult QueryRestartManager(IReadOnlyList<string> files, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// 检测占用进程：映像路径 / 进程名匹配 → 单次枚举并试开抽样 → Restart Manager。
/// 每个子阶段与整体都有时限；超时记中文警告并带着已找到的结果继续。
/// </summary>
public sealed class ProcessOccupancyDetector
{
    private readonly IProcessOccupancySource _source;
    private readonly ILog _log;
    private readonly OccupancyDetectOptions _opt;

    public ProcessOccupancyDetector(IProcessOccupancySource source, ILog? log = null, OccupancyDetectOptions? options = null)
    {
        _source = source;
        _log = log ?? NullLog.Instance;
        _opt = options ?? new OccupancyDetectOptions();
    }

    public IReadOnlyList<ProcessRef> Find(string directory, CancellationToken ct = default)
    {
        var overall = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow + Positive(_opt.OverallBudget);
        var found = new Dictionary<int, ProcessRef>();
        var self = _opt.SelfProcessId;
        var leafDir = WinPath.GetName(directory);

        _log.Info("[DetectProcesses] 按映像路径检查进程…");
        var phase = Stopwatch.StartNew();
        try
        {
            foreach (var p in _source.GetProcesses())
            {
                ct.ThrowIfCancellationRequested();
                if (Expired(deadline)) break;
                if (p.Pid == self || p.Pid <= 4 || found.ContainsKey(p.Pid)) continue;
                string? img = null;
                try { img = _source.GetImagePath(p.Pid); } catch { /* 无权限 */ }
                if (img != null && WinPath.IsSameOrUnder(img, directory))
                    found[p.Pid] = new ProcessRef(p.Pid, p.Name, img, "程序文件位于该目录");
                else if (KnownAppProcesses.IsLikelyAppProcess(p.Name, directory))
                    found[p.Pid] = new ProcessRef(p.Pid, p.Name, img, $"进程名与应用目录「{leafDir}」一致（可能是后台/托盘进程）");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.Warn("按映像路径检查进程失败：" + ex.Message); }
        _log.Info($"[DetectProcesses] 按映像路径检查进程完成（{found.Count} 个，{phase.ElapsedMilliseconds} ms）");

        var preferred = new List<string>();
        var others = new List<(string Path, DateTime Write)>();
        if (!Expired(deadline))
        {
            _log.Info("[DetectProcesses] 枚举目录文件…");
            phase.Restart();
            int seen = 0, skipped = 0;
            try
            {
                foreach (var f in _source.EnumerateFiles(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Expired(deadline)) break;
                    if (OccupancyFileFilter.ShouldSkip(f.Attributes)) { skipped++; continue; }
                    seen++;
                    if (VolatileFiles.IsLockProbeCandidate(f.RelativePath) || VolatileFiles.IsVolatile(f.RelativePath))
                        preferred.Add(f.FullPath);
                    else
                        others.Add((f.FullPath, f.LastWriteUtc));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.Warn("枚举目录文件失败：" + ex.Message); }
            _log.Info($"[DetectProcesses] 枚举目录文件完成（可用 {seen} 个，优先 {preferred.Count} 个，跳过 {skipped} 个，{phase.ElapsedMilliseconds} ms）");
        }

        var ranked = preferred
            .Concat(others.OrderByDescending(o => o.Write).Select(o => o.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var probeHits = new List<string>();
        var probeBudget = Min(_opt.ProbeTimeout, Remaining(deadline));
        if (probeBudget > TimeSpan.Zero && ranked.Count > 0)
        {
            _log.Info("[DetectProcesses] 试开文件以探测占用…");
            phase.Restart();
            var probeDeadline = DateTime.UtcNow + probeBudget;
            int tried = 0;
            var lastLog = Stopwatch.StartNew();
            foreach (var path in ranked)
            {
                ct.ThrowIfCancellationRequested();
                if (Expired(probeDeadline) || Expired(deadline)) break;
                if (tried >= _opt.ProbeFileLimit) break;
                tried++;
                try
                {
                    if (_source.IsExclusivelyLocked(path))
                        probeHits.Add(path);
                }
                catch { /* 单个文件探测失败忽略 */ }
                if (lastLog.Elapsed >= _opt.ProbeLogInterval)
                {
                    _log.Info($"[DetectProcesses] 试开文件 {tried}/{_opt.ProbeFileLimit}…");
                    lastLog.Restart();
                }
            }
            var timed = (Expired(probeDeadline) || Expired(deadline)) && tried < ranked.Count && tried < _opt.ProbeFileLimit;
            _log.Info($"[DetectProcesses] 试开文件完成（尝试 {tried} 个，命中 {probeHits.Count} 个，{phase.ElapsedMilliseconds} ms{(timed ? "，已达时限" : "")}）");
        }

        var rmFiles = BuildRestartManagerList(directory, ranked, probeHits);
        var rmBudget = Min(_opt.RestartManagerTimeout, Remaining(deadline));
        if (rmBudget > TimeSpan.Zero && rmFiles.Count > 0)
        {
            _log.Info($"[DetectProcesses] Restart Manager 查询 {rmFiles.Count} 个文件…");
            phase.Restart();
            try
            {
                var rm = _source.QueryRestartManager(rmFiles, rmBudget, ct);
                if (rm.TimedOut)
                    _log.Warn($"[DetectProcesses] Restart Manager 查询超时（已用时 {phase.ElapsedMilliseconds} ms，已跳过并继续）");
                else
                    _log.Info($"[DetectProcesses] Restart Manager 查询完成（发现 {rm.Processes.Count} 个进程，{phase.ElapsedMilliseconds} ms）");

                foreach (var lp in rm.Processes)
                {
                    if (lp.Pid == self || found.ContainsKey(lp.Pid)) continue;
                    string? img = null;
                    try { img = _source.GetImagePath(lp.Pid); } catch { }
                    var reason = lp.IsService ? "Windows 服务正在使用该目录中的文件" : "正在使用该目录中的文件";
                    found[lp.Pid] = new ProcessRef(lp.Pid, lp.Name, img, reason);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Warn("Restart Manager 查询失败（忽略，仅依赖映像路径与试开探测）：" + ex.Message);
            }
        }
        else if (rmFiles.Count > 0 && rmBudget <= TimeSpan.Zero)
        {
            _log.Warn("[DetectProcesses] Restart Manager 查询跳过（已达总时限）");
        }

        if (Expired(deadline) && overall.Elapsed >= _opt.OverallBudget)
            _log.Warn($"[DetectProcesses] 检测占用已达总时限（{overall.ElapsedMilliseconds} ms），返回已找到的 {found.Count} 个进程");
        else
            _log.Info($"[DetectProcesses] 检测占用结束（{found.Count} 个进程，{overall.ElapsedMilliseconds} ms）");

        return found.Values.ToList();
    }

    internal List<string> BuildRestartManagerList(string directory, IReadOnlyList<string> ranked, IReadOnlyList<string> probeHits)
    {
        var list = new List<string>();
        var root = WinPath.Normalize(directory).TrimEnd('\\');
        list.Add(root);
        foreach (var f in ranked.Take(_opt.RestartManagerFileLimit))
        {
            if (!list.Contains(f, StringComparer.OrdinalIgnoreCase))
                list.Add(f);
        }
        foreach (var hit in probeHits)
        {
            if (!list.Contains(hit, StringComparer.OrdinalIgnoreCase))
                list.Add(hit);
        }
        return list;
    }

    private static TimeSpan Positive(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t;
    private static bool Expired(DateTime deadline) => DateTime.UtcNow >= deadline;
    private static TimeSpan Remaining(DateTime deadline)
    {
        var left = deadline - DateTime.UtcNow;
        return left < TimeSpan.Zero ? TimeSpan.Zero : left;
    }
    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
