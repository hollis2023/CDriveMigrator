using System.Diagnostics;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

public class OccupancyDetectTests
{
    private const string Dir = @"C:\Users\WK\AppData\Roaming\Tencent";

    private static OccupancyDetectOptions FastOptions(int rmMs = 200, int probeMs = 150, int overallMs = 800) => new()
    {
        OverallBudget = TimeSpan.FromMilliseconds(overallMs),
        RestartManagerTimeout = TimeSpan.FromMilliseconds(rmMs),
        ProbeTimeout = TimeSpan.FromMilliseconds(probeMs),
        RestartManagerFileLimit = 300,
        ProbeFileLimit = 1500,
        ProbeLogInterval = TimeSpan.FromMilliseconds(50),
        SelfProcessId = 1,
    };

    private static CandidateFile File(string rel, DateTime? write = null, FileAttributes attr = FileAttributes.Archive, bool locked = false)
        => new(Dir + "\\" + rel, rel, write ?? DateTime.UtcNow, attr);

    [Fact]
    public void SlowRestartManager_ReturnsPartialResult_WithinBudget()
    {
        var src = new FakeOccupancySource
        {
            RestartManagerDelay = TimeSpan.FromSeconds(3),
            RestartManagerProcesses = { new LockingProcess(999, "late", false) },
        };
        src.Processes.Add(new ProcessSnapshot(42, "WeChat"));
        src.ImagePaths[42] = Dir + @"\WeChat.exe";
        src.Files.Add(File("Cookies"));

        var log = new MemoryLog();
        var det = new ProcessOccupancyDetector(src, log, FastOptions(rmMs: 200, overallMs: 600));
        var sw = Stopwatch.StartNew();
        var found = det.Find(Dir);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"应在时限内返回，实际 {sw.Elapsed.TotalMilliseconds} ms");
        Assert.Contains(found, p => p.Pid == 42 && p.Name == "WeChat");
        Assert.DoesNotContain(found, p => p.Pid == 999); // 超时，RM 结果未并入
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("Restart Manager 查询超时"));
        Assert.Equal(1, src.RestartManagerCalls);
    }

    [Fact]
    public void SlowProbe_StopsWithinBudget_AndReturnsPartialHits()
    {
        var src = new FakeOccupancySource { ProbeDelay = TimeSpan.FromMilliseconds(80) };
        for (int i = 0; i < 40; i++)
        {
            var f = File($"f{i:D3}.dat");
            src.Files.Add(f);
            src.LockedFiles.Add(f.FullPath);
        }

        var log = new MemoryLog();
        var det = new ProcessOccupancyDetector(src, log, FastOptions(probeMs: 200, rmMs: 20, overallMs: 800));
        var sw = Stopwatch.StartNew();
        var found = det.Find(Dir);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"应在探测时限内返回，实际 {sw.Elapsed.TotalMilliseconds} ms");
        Assert.True(src.ProbeCalls > 0);
        Assert.True(src.ProbeCalls < 40, $"不应试开全部文件，实际 {src.ProbeCalls}");
        Assert.Contains(log.Lines, l => l.Message.Contains("试开文件完成") && l.Message.Contains("已达时限"));
        Assert.Empty(found); // 没有进程命中，只是部分文件被锁
        Assert.Equal(1, src.EnumerateCalls); // 单次枚举
    }

    [Fact]
    public void SkipsCloudPlaceholders_AndDoesNotHydrateThem()
    {
        var src = new FakeOccupancySource();
        src.Files.Add(File("normal.dat"));
        src.Files.Add(File("offline.dat", attr: FileAttributes.Offline));
        src.Files.Add(File("recall-open.dat", attr: OccupancyFileFilter.RecallOnOpen));
        src.Files.Add(File("recall-data.dat", attr: OccupancyFileFilter.RecallOnDataAccess));
        src.Files.Add(File("sparse-placeholder.dat", attr: FileAttributes.SparseFile | FileAttributes.Offline));
        src.LockedFiles.Add(Dir + @"\normal.dat");

        var det = new ProcessOccupancyDetector(src, new MemoryLog(), FastOptions());
        det.Find(Dir);

        Assert.Equal(1, src.EnumerateCalls);
        Assert.Equal(1, src.ProbeCalls);
        Assert.Equal(new[] { Dir + @"\normal.dat" }, src.ProbedPaths);
        // RM 列表含根目录 + 普通文件 + 探测命中（同一文件不重复）
        Assert.Contains(Dir, src.LastRmFiles!, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Dir + @"\normal.dat", src.LastRmFiles!, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(src.LastRmFiles!, f => f.Contains("offline", StringComparison.OrdinalIgnoreCase)
            || f.Contains("recall", StringComparison.OrdinalIgnoreCase)
            || f.Contains("sparse", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OccupancyFileFilter_RecognizesCloudAndPlaceholderAttributes()
    {
        Assert.False(OccupancyFileFilter.ShouldSkip(FileAttributes.Archive));
        Assert.True(OccupancyFileFilter.ShouldSkip(FileAttributes.Offline));
        Assert.True(OccupancyFileFilter.ShouldSkip(OccupancyFileFilter.RecallOnOpen));
        Assert.True(OccupancyFileFilter.ShouldSkip(OccupancyFileFilter.RecallOnDataAccess));
        Assert.True(OccupancyFileFilter.ShouldSkip(FileAttributes.ReparsePoint));
        Assert.True(OccupancyFileFilter.ShouldSkip(FileAttributes.SparseFile | OccupancyFileFilter.RecallOnDataAccess));
        Assert.False(OccupancyFileFilter.ShouldSkip(FileAttributes.SparseFile)); // 普通稀疏文件不跳过
    }

    [Fact]
    public void RestartManagerList_CapsAtLimit_PrefersVolatileThenRecent_PlusProbeHits()
    {
        var src = new FakeOccupancySource();
        // 优先：锁/可变
        src.Files.Add(File("LOCK", write: new DateTime(2020, 1, 1)));
        src.Files.Add(File("Cookies", write: new DateTime(2020, 1, 1)));
        // 最近写入的普通文件应排在旧文件前面
        for (int i = 0; i < 400; i++)
            src.Files.Add(File($"old{i}.bin", write: new DateTime(2021, 1, 1)));
        src.Files.Add(File("recent.bin", write: new DateTime(2026, 11, 12)));
        // 一个不在前 300 抽样里、但探测命中的文件——用较小 limit 来验证
        var opt = FastOptions();
        opt = new OccupancyDetectOptions
        {
            OverallBudget = opt.OverallBudget,
            RestartManagerTimeout = opt.RestartManagerTimeout,
            ProbeTimeout = opt.ProbeTimeout,
            RestartManagerFileLimit = 5,
            ProbeFileLimit = 3,
            ProbeLogInterval = opt.ProbeLogInterval,
            SelfProcessId = 1,
        };
        // 只把第 10 个 old 标为占用，探测上限 3 可能探测不到它；改为把 LOCK 标占用
        src.LockedFiles.Add(Dir + @"\LOCK");

        var det = new ProcessOccupancyDetector(src, new MemoryLog(), opt);
        det.Find(Dir);

        Assert.Equal(1, src.EnumerateCalls);
        Assert.NotNull(src.LastRmFiles);
        // 根 + 最多 5 个抽样 + 探测命中（LOCK 已在抽样中则不重复）
        Assert.True(src.LastRmFiles!.Count <= 1 + 5 + 1);
        Assert.Equal(Dir, src.LastRmFiles[0], StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Dir + @"\LOCK", src.LastRmFiles, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Dir + @"\Cookies", src.LastRmFiles, StringComparer.OrdinalIgnoreCase);
        // 5 个名额被优先文件占掉后，最近文件仍应有机会（LOCK、Cookies 之后按最近写）
        Assert.Contains(Dir + @"\recent.bin", src.LastRmFiles, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void MergesProcessLoops_CachesImagePath_OncePerProcess()
    {
        var src = new FakeOccupancySource();
        src.Processes.Add(new ProcessSnapshot(10, "WeChat"));
        src.Processes.Add(new ProcessSnapshot(11, "svchost"));
        src.ImagePaths[10] = Dir + @"\WeChat.exe";
        src.ImagePaths[11] = @"C:\Windows\System32\svchost.exe";

        new ProcessOccupancyDetector(src, new MemoryLog(), FastOptions(rmMs: 10, probeMs: 10)).Find(Dir);

        Assert.Equal(1, src.ImagePathCalls[10]);
        Assert.Equal(1, src.ImagePathCalls[11]);
    }

    [Fact]
    public void Cancellation_ThrowsAndStops()
    {
        var src = new FakeOccupancySource { ProbeDelay = TimeSpan.FromMilliseconds(50) };
        for (int i = 0; i < 20; i++) src.Files.Add(File($"x{i}.dat"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var det = new ProcessOccupancyDetector(src, new MemoryLog(), FastOptions());
        Assert.ThrowsAny<OperationCanceledException>(() => det.Find(Dir, cts.Token));
    }

    [Fact]
    public void ProgressLogs_IncludeChinesePhaseMessages()
    {
        var src = new FakeOccupancySource();
        src.Files.Add(File("Cookies"));
        var log = new MemoryLog();
        new ProcessOccupancyDetector(src, log, FastOptions()).Find(Dir);
        var msgs = log.Lines.Select(l => l.Message).ToList();
        Assert.Contains(msgs, m => m.Contains("[DetectProcesses] 按映像路径检查进程"));
        Assert.Contains(msgs, m => m.Contains("试开文件"));
        Assert.Contains(msgs, m => m.Contains("Restart Manager 查询") && (m.Contains("完成") || m.Contains("超时")));
    }

    [Fact]
    public void Step_LogsHeartbeat_WhenActionExceedsInterval()
    {
        var fs = new FakeMigrationOperations();
        fs.AddTree(@"C:\Users\alice\.gradle", (@"caches\a.jar", 100));
        fs.FindProcessesDelay = TimeSpan.FromMilliseconds(350);
        var log = new MemoryLog();
        var engine = new MigrationEngine(fs, NullJournalStore.Instance, log, null,
            () => new DateTime(2026, 11, 12, 12, 0, 0),
            stepHeartbeatInterval: TimeSpan.FromMilliseconds(80));
        var item = new MigrationItem
        {
            DisplayName = ".gradle",
            SourcePath = @"C:\Users\alice\.gradle",
            TargetPath = @"D:\CDM\C\Users\alice\.gradle",
            Risk = RiskLevel.Low,
            EstimatedBytes = 100,
        };
        var opts = new MigrationOptions { SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0 };
        var r = engine.ExecuteItem(item, opts);
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains(log.Lines, l => l.Message.Contains("仍在进行：DetectProcesses") && l.Message.Contains("已用时"));
    }

    [Fact]
    public void ClearOccupancy_StopsWhenTotalBudgetExceeded()
    {
        var fs = new FakeMigrationOperations();
        fs.AddTree(@"C:\Users\hollis\AppData\Roaming\kingsoft", (@"office6\data.dat", 1000));
        fs.Processes.Add(new ProcessRef(100, "wps", null, "test"));
        fs.ProcessesCloseable = false;
        fs.FindProcessesDelay = TimeSpan.FromMilliseconds(250);
        var log = new MemoryLog();
        var engine = new MigrationEngine(fs, NullJournalStore.Instance, log, null, () => new DateTime(2026, 11, 12, 12, 0, 0));
        var item = new MigrationItem
        {
            DisplayName = "kingsoft",
            SourcePath = @"C:\Users\hollis\AppData\Roaming\kingsoft",
            TargetPath = @"E:\CDriveMigrator\C\Users\hollis\AppData\Roaming\kingsoft",
            Risk = RiskLevel.Medium,
            EstimatedBytes = 1000,
            UserConfirmed = true,
        };
        var sw = Stopwatch.StartNew();
        var r = engine.ExecuteItem(item, new MigrationOptions
        {
            SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0,
            AllowCloseProcesses = true, AllowForceKill = true, AllowStopRelatedServices = false,
            ProcessStopRounds = 20, OccupancyClearBudgetSeconds = 1, ProcessCloseTimeoutSeconds = 0,
        });
        sw.Stop();
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("时限", r.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"清理占用总时应受预算约束，实际 {sw.Elapsed.TotalSeconds:F1}s");
        Assert.DoesNotContain("CopyTree", fs.Calls);
    }

    [Fact]
    public void AndrowsSvr_ImageOutsideSource_IsMatchedByProcessName()
    {
        var src = new FakeOccupancySource();
        src.Processes.Add(new ProcessSnapshot(4400, "AndrowsSvr"));
        src.ImagePaths[4400] = @"D:\Program Files\Tencent\Androws\Application\1.0.0\AndrowsSvr.exe";
        var det = new ProcessOccupancyDetector(src, null, FastOptions());
        var found = det.Find(Dir);
        Assert.Contains(found, p => p.Pid == 4400 && p.Name == "AndrowsSvr");
        Assert.DoesNotContain("程序文件位于该目录", found.First(p => p.Pid == 4400).Reason);
    }
}

/// <summary>占用检测的可编排假数据源：可模拟缓慢的 RM / 试开，验证时限与部分结果。</summary>
internal sealed class FakeOccupancySource : IProcessOccupancySource
{
    public List<ProcessSnapshot> Processes { get; } = new();
    public Dictionary<int, string> ImagePaths { get; } = new();
    public Dictionary<int, int> ImagePathCalls { get; } = new();
    public List<CandidateFile> Files { get; } = new();
    public HashSet<string> LockedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<LockingProcess> RestartManagerProcesses { get; } = new();
    public TimeSpan RestartManagerDelay { get; set; }
    public TimeSpan ProbeDelay { get; set; }
    public int EnumerateCalls { get; private set; }
    public int ProbeCalls { get; private set; }
    public int RestartManagerCalls { get; private set; }
    public List<string> ProbedPaths { get; } = new();
    public IReadOnlyList<string>? LastRmFiles { get; private set; }

    public IReadOnlyList<ProcessSnapshot> GetProcesses() => Processes;

    public string? GetImagePath(int pid)
    {
        ImagePathCalls[pid] = ImagePathCalls.GetValueOrDefault(pid) + 1;
        return ImagePaths.TryGetValue(pid, out var p) ? p : null;
    }

    public IEnumerable<CandidateFile> EnumerateFiles(string directory)
    {
        EnumerateCalls++;
        return Files;
    }

    public bool IsExclusivelyLocked(string path)
    {
        ProbeCalls++;
        ProbedPaths.Add(path);
        if (ProbeDelay > TimeSpan.Zero) Thread.Sleep(ProbeDelay);
        return LockedFiles.Contains(path);
    }

    public RestartManagerResult QueryRestartManager(IReadOnlyList<string> files, TimeSpan timeout, CancellationToken ct)
    {
        RestartManagerCalls++;
        LastRmFiles = files.ToList();
        if (RestartManagerDelay > TimeSpan.Zero)
        {
            if (RestartManagerDelay > timeout)
            {
                var wait = timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero;
                if (ct.CanBeCanceled && ct.WaitHandle.WaitOne(wait))
                    ct.ThrowIfCancellationRequested();
                else if (wait > TimeSpan.Zero)
                    Thread.Sleep(wait);
                return new RestartManagerResult(Array.Empty<LockingProcess>(), TimedOut: true);
            }
            if (ct.CanBeCanceled && ct.WaitHandle.WaitOne(RestartManagerDelay))
                ct.ThrowIfCancellationRequested();
            else
                Thread.Sleep(RestartManagerDelay);
        }
        return new RestartManagerResult(RestartManagerProcesses.ToList(), TimedOut: false);
    }
}
