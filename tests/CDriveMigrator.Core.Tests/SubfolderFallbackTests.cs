using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Tests;

public class SubfolderFallbackPolicyTests
{
    private static readonly MigrationOptions On = new() { AllowSubfolderFallback = true, SubfolderFallbackMinBytes = 50L * 1024 * 1024 };
    private static readonly MigrationOptions Off = new() { AllowSubfolderFallback = false };

    [Fact]
    public void ShouldTrigger_OnlyOnNoHolderAccessDenied()
    {
        var denied = new RenameAccessDeniedException("改名失败（拒绝访问）");
        Assert.True(SubfolderFallback.ShouldTrigger(On, denied, fallbackDepth: 0, failedItemBytes: 1));
        Assert.False(SubfolderFallback.ShouldTrigger(Off, denied, 0, 1));
        Assert.False(SubfolderFallback.ShouldTrigger(On, new StepFailedException("复制失败"), 0, 1));
        Assert.False(SubfolderFallback.ShouldTrigger(On, new IOException("Access denied"), 0, 1));
    }

    [Fact]
    public void ShouldTrigger_WhenOnlyProtectedHolders()
    {
        var ex = new RenameAccessDeniedException("锁", new[]
        {
            new ProcessRef(4, "lsass", @"C:\Windows\System32\lsass.exe", "x"),
            new ProcessRef(1234, "explorer", @"C:\Windows\explorer.exe", "x"),
        });
        Assert.True(ex.AllHoldersUnkillable);
        Assert.True(SubfolderFallback.ShouldTrigger(On, ex, 0, 1));
    }

    [Fact]
    public void ShouldTrigger_FalseWhenKillableHolderPresent()
    {
        var ex = new RenameAccessDeniedException("锁", new[]
        {
            new ProcessRef(42, "QQ", @"C:\Program Files\Tencent\QQ\QQ.exe", "x"),
            new ProcessRef(1234, "explorer", @"C:\Windows\explorer.exe", "x"),
        });
        Assert.False(ex.AllHoldersUnkillable);
        Assert.False(SubfolderFallback.ShouldTrigger(On, ex, 0, 1));
    }

    [Theory]
    [InlineData("QQProtect", true)]
    [InlineData("QQPCMgr", true)]
    [InlineData("QQPCRTP", true)]
    [InlineData("TSVulFw", true)]
    [InlineData("QMDL", true)]
    [InlineData("TxGameAssistant", true)]
    [InlineData("TxBugReport", true)]
    [InlineData("WeChatProtect", true)]
    [InlineData("WeChat", false)]
    [InlineData("QQ", false)]
    [InlineData("xwechat", false)]
    [InlineData("Documents", false)]
    public void Denylist_MatchesProtectedComponentNames(string name, bool blocked) =>
        Assert.Equal(blocked, SubfolderFallback.IsProtectedComponentName(name));

    [Fact]
    public void Select_AppliesThresholdReparseDriversDenylistAndRisk()
    {
        const long mb = 1024L * 1024;
        var children = new[]
        {
            new SubfolderEntry(@"C:\t\WeChat", "WeChat", IsReparse: false, Bytes: 80 * mb, DriverFiles: 0),
            new SubfolderEntry(@"C:\t\small", "small", IsReparse: false, Bytes: 10 * mb, DriverFiles: 0),
            new SubfolderEntry(@"C:\t\linked", "linked", IsReparse: true, Bytes: 90 * mb, DriverFiles: 0),
            new SubfolderEntry(@"C:\t\QQProtect", "QQProtect", IsReparse: false, Bytes: 90 * mb, DriverFiles: 0),
            new SubfolderEntry(@"C:\t\drivers", "drivers", IsReparse: false, Bytes: 90 * mb, DriverFiles: 2),
            new SubfolderEntry(@"C:\t\secure", "secure", IsReparse: false, Bytes: 90 * mb, DriverFiles: 0),
            new SubfolderEntry(@"C:\t\QQ", "QQ", IsReparse: false, Bytes: 50 * mb, DriverFiles: 0),
        };
        var (cand, skip) = SubfolderFallback.Select(children, 50 * mb, path =>
            path.EndsWith("secure", StringComparison.OrdinalIgnoreCase)
                ? new RiskAssessment { Level = RiskLevel.DoNotMigrate, Reasons = new[] { "安全软件" } }
                : new RiskAssessment { Level = RiskLevel.Medium, Reasons = new[] { "ok" } });

        Assert.Equal(2, cand.Count);
        Assert.Contains(cand, c => c.Name == "WeChat");
        Assert.Contains(cand, c => c.Name == "QQ");
        Assert.Contains(skip, s => s.Name == "small" && s.Reason.Contains("小于"));
        Assert.Contains(skip, s => s.Name == "linked" && s.Reason.Contains("联接"));
        Assert.Contains(skip, s => s.Name == "QQProtect" && s.Reason.Contains("保护组件"));
        Assert.Contains(skip, s => s.Name == "drivers" && s.Reason.Contains(".sys"));
        Assert.Contains(skip, s => s.Name == "secure" && s.Reason.Contains("不迁"));
    }

    [Fact]
    public void DepthBound_OnlyRecursesWhenLargeEnough_AndMaxDepth2()
    {
        var denied = new RenameAccessDeniedException("拒绝访问");
        const long mb = 1024L * 1024;
        // depth 0 always allowed
        Assert.True(SubfolderFallback.ShouldTrigger(On, denied, 0, 1));
        // depth 1 requires size >= 4 * threshold (200 MB)
        Assert.False(SubfolderFallback.ShouldTrigger(On, denied, 1, 60 * mb));
        Assert.True(SubfolderFallback.ShouldTrigger(On, denied, 1, 200 * mb));
        // depth 2 is the max, no further
        Assert.False(SubfolderFallback.ShouldTrigger(On, denied, 2, 999 * mb));
        Assert.True(SubfolderFallback.CanRecurseDeeper(0));
        Assert.True(SubfolderFallback.CanRecurseDeeper(1));
        Assert.False(SubfolderFallback.CanRecurseDeeper(2));
    }

    [Fact]
    public void Summarize_ChineseMessageListsCountsAndNames()
    {
        var attempted = new[]
        {
            new ItemResult { DisplayName = "Tencent/WeChat", Outcome = ItemOutcome.Succeeded, BytesMoved = 100L * 1024 * 1024, Message = "迁移成功" },
            new ItemResult { DisplayName = "Tencent/QQ", Outcome = ItemOutcome.RolledBack, Message = "失败并已回滚：改名失败（拒绝访问）" },
        };
        var skipped = new[] { new SubfolderSkip("QQProtect", @"C:\t\QQProtect", "保护组件") };
        var msg = SubfolderFallback.Summarize(attempted, skipped);
        Assert.Contains("部分迁移：已迁 1 个子目录", msg);
        Assert.Contains("跳过 1 个", msg);
        Assert.Contains("QQProtect", msg);
        Assert.Contains("保护组件", msg);
        Assert.Contains("失败 1 个", msg);
        Assert.Contains("Tencent/QQ", msg);
        Assert.Contains("已迁：Tencent/WeChat", msg);
        Assert.Contains("顶层目录仍保留为普通文件夹", msg);
    }
}

public class SubfolderFallbackEngineTests
{
    private const string Src = @"C:\Users\WK\AppData\Roaming\Tencent";
    private const string Dst = @"D:\CDriveMigrator\C\Users\WK\AppData\Roaming\Tencent";
    private static readonly DateTime Now = new(2026, 11, 12, 12, 0, 0);
    private const long Mb = 1024L * 1024;

    private static FakeMigrationOperations NewFs()
    {
        var fs = new FakeMigrationOperations();
        fs.AddTree(Src,
            (@"WeChat\data.bin", 80 * Mb),
            (@"QQ\data.bin", 60 * Mb),
            (@"QQProtect\svc.exe", 70 * Mb),
            (@"small\a.txt", 10));
        fs.MoveAlwaysFailPaths.Add(Src);
        return fs;
    }

    private static MigrationItem Item() => new()
    {
        DisplayName = "Tencent", SourcePath = Src, TargetPath = Dst,
        Risk = RiskLevel.Medium, EstimatedBytes = 210 * Mb, UserConfirmed = true,
    };

    private static MigrationOptions Opts(bool fallback = true) => new()
    {
        SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0,
        RenameRetryCount = 2, RenameRetryDelayMilliseconds = 0,
        AllowCloseProcesses = true, AllowForceKill = true,
        AllowSubfolderFallback = fallback,
        SubfolderFallbackMinBytes = 50 * Mb,
    };

    private static MigrationEngine Engine(FakeMigrationOperations fs, Func<string, RiskAssessment>? reassess = null, ILog? log = null, IHandleOccupancyScanner? scanner = null, IMinifilterLister? filters = null) =>
        new(fs, NullJournalStore.Instance, log ?? new MemoryLog(), reassess, () => Now, scanner, minifilters: filters);

    [Fact]
    public void Fallback_MigratesLargeChildren_SkipsProtected_LeavesParentAsRealFolder()
    {
        var fs = NewFs();
        var r = Engine(fs).ExecuteItem(Item(), Opts());

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains("部分迁移", r.Message);
        Assert.Contains("已迁 2 个子目录", r.Message);
        Assert.Contains("QQProtect", r.Message);
        Assert.Contains("保护组件", r.Message);
        Assert.Equal(2, r.ChildResults.Count(c => c.Outcome == ItemOutcome.Succeeded));
        Assert.False(fs.IsReparsePoint(Src));
        Assert.Contains(Src, fs.Dirs);
        Assert.True(fs.IsReparsePoint(Src + @"\WeChat"));
        Assert.True(fs.IsReparsePoint(Src + @"\QQ"));
        Assert.False(fs.IsReparsePoint(Src + @"\QQProtect"));
        Assert.Equal(WinPath.Combine(Dst, "WeChat"), fs.GetJunctionTarget(Src + @"\WeChat"));
        Assert.Equal(80 * Mb, fs.Files[WinPath.Combine(Dst, @"WeChat\data.bin")]);
        Assert.True(fs.DirectoryExists(Src + @"\QQProtect"));
        Assert.True(fs.DirectoryExists(Src + @"\small"));
    }

    [Fact]
    public void Fallback_Disabled_KeepsOriginalFailure()
    {
        var fs = NewFs();
        var r = Engine(fs).ExecuteItem(Item(), Opts(fallback: false));
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("未识别到具体占用进程", r.Message);
        Assert.DoesNotContain("部分迁移", r.Message);
        Assert.False(fs.IsReparsePoint(Src + @"\WeChat"));
        Assert.Empty(r.ChildResults);
    }

    [Fact]
    public void Fallback_NotTriggered_WhenKillableHolderIdentified()
    {
        var fs = NewFs();
        fs.MoveAlwaysFailPaths.Clear();
        fs.MoveFailTimesRemaining = 8;
        fs.ProcessesCloseable = false;
        fs.ProcessToAddOnMoveFail = new ProcessRef(77, "QQ", @"C:\Program Files\Tencent\QQ\QQ.exe", "lock");
        var r = Engine(fs).ExecuteItem(Item(), Opts());
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("QQ", r.Message);
        Assert.DoesNotContain("部分迁移", r.Message);
        Assert.False(fs.IsReparsePoint(Src + @"\WeChat"));
    }

    [Fact]
    public void PerChildRollbackIsolation_OneChildFailsOthersStayMigrated()
    {
        var fs = NewFs();
        fs.MoveAlwaysFailPaths.Add(Src + @"\QQ");
        var r = Engine(fs).ExecuteItem(Item(), Opts());

        Assert.Equal(ItemOutcome.PartialSuccess, r.Outcome);
        Assert.Contains("失败 1 个", r.Message);
        Assert.Contains("Tencent/QQ", r.Message);
        Assert.True(fs.IsReparsePoint(Src + @"\WeChat"));
        Assert.Equal(80 * Mb, fs.Files[WinPath.Combine(Dst, @"WeChat\data.bin")]);
        Assert.False(fs.IsReparsePoint(Src + @"\QQ"));
        Assert.Equal(60 * Mb, fs.Files[Src + @"\QQ\data.bin"]);
        Assert.DoesNotContain(fs.Files.Keys, k => k.StartsWith(WinPath.Combine(Dst, "QQ") + @"\", StringComparison.OrdinalIgnoreCase));
        Assert.False(fs.IsReparsePoint(Src));
    }

    [Fact]
    public void Records_WrittenPerSuccessfulChild_NotForParent()
    {
        var fs = NewFs();
        var r = Engine(fs).ExecuteItem(Item(), Opts());
        var applied = MigrationRecordStore.Apply(new(), JobKind.Migrate, new[] { r });
        Assert.Equal(2, applied.Count);
        Assert.DoesNotContain(applied, x => WinPath.EqualsPath(x.SourcePath, Src));
        Assert.Contains(applied, x => WinPath.EqualsPath(x.SourcePath, Src + @"\WeChat") && x.State == RecordState.Migrated);
        Assert.Contains(applied, x => WinPath.EqualsPath(x.SourcePath, Src + @"\QQ") && x.State == RecordState.Migrated);
        Assert.All(applied, x => Assert.True(x.Bytes > 0));
    }

    [Fact]
    public void ParentTargetPrecheck_AllowsExistingParentDirectory()
    {
        var fs = NewFs();
        // 父目标已预先存在（空目录）。顶层会记 TargetPreExisted，回滚后重建空父目录；
        // 子目录迁移不应把「父目录已存在」当成冲突。
        fs.Dirs.Add(Dst);
        var r = Engine(fs).ExecuteItem(Item(), Opts());
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.True(fs.IsReparsePoint(Src + @"\WeChat"));
        Assert.True(fs.IsReparsePoint(Src + @"\QQ"));
        Assert.True(fs.DirectoryExists(Dst));
        Assert.False(fs.IsReparsePoint(Dst));
        Assert.Equal(80 * Mb, fs.Files[WinPath.Combine(Dst, @"WeChat\data.bin")]);

        // 再向已有非空父目录下迁一个新的子目录，不应误伤父目录里已有的文件
        fs.Files[Dst + @"\already-there.txt"] = 1;
        fs.AddTree(Src + @"\Documents", (@"f.bin", 55 * Mb));
        var child = new MigrationItem
        {
            DisplayName = "Tencent/Documents", SourcePath = Src + @"\Documents",
            TargetPath = WinPath.Combine(Dst, "Documents"),
            Risk = RiskLevel.Medium, EstimatedBytes = 55 * Mb, UserConfirmed = true,
        };
        var r2 = Engine(fs).ExecuteItem(child, Opts(fallback: false));
        Assert.Equal(ItemOutcome.Succeeded, r2.Outcome);
        Assert.Equal(1, fs.Files[Dst + @"\already-there.txt"]);
        Assert.Equal(55 * Mb, fs.Files[WinPath.Combine(Dst, @"Documents\f.bin")]);
    }

    [Fact]
    public void DepthBound_RecursesOneMoreLevel_ForLargeLockedChild()
    {
        var fs = new FakeMigrationOperations();
        // Tencent locked; WeChat also locked and 250MB > 200MB; its children migrate
        fs.AddTree(Src,
            (@"WeChat\All Users\db.bin", 220 * Mb),
            (@"WeChat\config.ini", 5 * Mb),
            (@"QQ\data.bin", 60 * Mb));
        fs.MoveAlwaysFailPaths.Add(Src);
        fs.MoveAlwaysFailPaths.Add(Src + @"\WeChat");

        var r = Engine(fs).ExecuteItem(Item(), Opts());
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.False(fs.IsReparsePoint(Src));
        Assert.False(fs.IsReparsePoint(Src + @"\WeChat")); // WeChat 本身仍是普通文件夹
        Assert.True(fs.IsReparsePoint(Src + @"\WeChat\All Users"));
        Assert.True(fs.IsReparsePoint(Src + @"\QQ"));
        var leaves = SubfolderFallback.FlattenLeaves(r.ChildResults);
        Assert.Contains(leaves, c => c.DisplayName.Contains("All Users") && c.Outcome == ItemOutcome.Succeeded);
    }

    [Fact]
    public void DepthBound_DoesNotRecurseWhenChildBelowThresholdTimes4()
    {
        var fs = new FakeMigrationOperations();
        fs.AddTree(Src,
            (@"WeChat\All Users\db.bin", 80 * Mb), // WeChat total ~80MB < 200MB
            (@"QQ\data.bin", 60 * Mb));
        fs.MoveAlwaysFailPaths.Add(Src);
        fs.MoveAlwaysFailPaths.Add(Src + @"\WeChat");

        var r = Engine(fs).ExecuteItem(Item(), Opts());
        Assert.Equal(ItemOutcome.PartialSuccess, r.Outcome);
        Assert.False(fs.IsReparsePoint(Src + @"\WeChat\All Users"));
        Assert.True(fs.IsReparsePoint(Src + @"\QQ"));
        Assert.False(fs.IsReparsePoint(Src + @"\WeChat"));
    }

    [Fact]
    public void Cancellation_StopsRemainingChildren()
    {
        var fs = NewFs();
        using var cts = new CancellationTokenSource();
        // 顶层改名一直失败（不会走到 AfterMove）；第一个子目录改名成功后取消，后续子目录应跳过
        fs.AfterMove = () => cts.Cancel();
        var r = Engine(fs).ExecuteItem(Item(), Opts(), ct: cts.Token);

        Assert.False(fs.IsReparsePoint(Src));
        var migrated = new[] { Src + @"\WeChat", Src + @"\QQ" }.Count(fs.IsReparsePoint);
        Assert.Equal(1, migrated);
        Assert.Contains(r.ChildResults, c => c.Outcome == ItemOutcome.Succeeded);
        Assert.Contains(r.ChildResults, c => c.Outcome == ItemOutcome.Skipped && c.Message.Contains("取消"));
        Assert.Contains("已取消", r.Message);
    }

    [Fact]
    public void DeepScanDiagnostics_AlwaysLogged_AndHintWhenEmpty()
    {
        var fs = NewFs();
        var log = new MemoryLog();
        var scanner = new FakeHandleScanner
        {
            SystemHandlesEnumerated = 12345,
            FileHandlesConsidered = 678,
            OpenProcessFailedCount = 3,
        };
        scanner.OpenProcessFailedNames.AddRange(new[] { "csrss", "MsMpEng", "QQProtect" });
        var filters = new FakeMinifilterLister { Names = { "WdFilter", "QQProtect", "storqosflt" } };

        var r = Engine(fs, log: log, scanner: scanner, filters: filters).ExecuteItem(Item(), Opts());

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains(log.Lines, l => l.Message.Contains("系统句柄共 12345 个") &&
                                       l.Message.Contains("File 类型 678") &&
                                       l.Message.Contains("无法打开的进程 3 个") &&
                                       l.Message.Contains("QQProtect") &&
                                       l.Message.Contains("匹配 0 个"));
        Assert.Contains(log.Lines, l => l.Message.Contains("自我保护") && l.Message.Contains("QQProtect") && l.Message.Contains("子目录"));
        Assert.Contains(log.Lines, l => l.Message.Contains("已加载的文件系统筛选器") &&
                                       l.Message.Contains("WdFilter") &&
                                       l.Message.Contains("QQProtect") &&
                                       l.Message.Contains("仅诊断"));
    }
}

internal sealed class FakeMinifilterLister : IMinifilterLister
{
    public List<string> Names { get; } = new();
    public IReadOnlyList<string> ListLoadedFilters() => Names.ToList();
}

public class SubfolderScanSizeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cdm-fallback-scan-" + Guid.NewGuid().ToString("N"));

    public SubfolderScanSizeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void DirectorySizer_ExcludesJunctionOrSymlinkChildren()
    {
        var parent = Path.Combine(_root, "Tencent");
        var kept = Path.Combine(parent, "small");
        Directory.CreateDirectory(kept);
        File.WriteAllBytes(Path.Combine(kept, "a.bin"), new byte[2000]);
        File.WriteAllBytes(Path.Combine(parent, "root.bin"), new byte[100]);

        var outside = Path.Combine(_root, "already-migrated-target");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "big.bin"), new byte[80_000]);
        var link = Path.Combine(parent, "WeChat");
        bool linked = true;
        try { Directory.CreateSymbolicLink(link, outside); } catch { linked = false; }

        var stats = DirectorySizer.Measure(parent);
        Assert.Equal(2100, stats.TotalBytes); // 不计入联接下的 80000
        if (linked) Assert.True(stats.InnerReparsePoints >= 1);

        // 父目录本身不是联接，扫描过滤不会因「子目录已迁」而隐藏它
        var item = new ScanItem
        {
            Name = "Tencent",
            Path = parent,
            Kind = ScanItemKind.AppDataRoamingFolder,
            Stats = stats,
            IsReparsePoint = false,
            Risk = new RiskAssessment { Level = RiskLevel.Medium },
        };
        var records = new[]
        {
            new MigrationRecord
            {
                Id = Guid.NewGuid(), DisplayName = "Tencent/WeChat",
                SourcePath = link, TargetPath = outside, State = RecordState.Migrated, Bytes = 80_000,
            },
        };
        var filtered = MigratedScanFilter.Apply(new[] { item }, records);
        Assert.Single(filtered);
        Assert.Equal("Tencent", filtered[0].Name);
        Assert.Equal(2100, filtered[0].Stats.TotalBytes);
    }
}
