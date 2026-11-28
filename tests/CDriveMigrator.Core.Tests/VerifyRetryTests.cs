using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

/// <summary>复现豆包（Chromium/Electron User Data）实测失败：校验瞬间 WAL/journal 文件大小变化。</summary>
public class VerifyRetryTests
{
    private const string Src = @"C:\Users\hollis\AppData\Local\Doubao";
    private const string Dst = @"E:\CDriveMigrator\C\Users\hollis\AppData\Local\Doubao";
    private const string Wal = Src + @"\User Data\Profile 3\DIPS-wal";
    private const string Journal = Src + @"\User Data\Profile 3\Cache\No_Vary_Search\journal.baj";
    private static readonly MigrationOptions Opts = new() { SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0, VerifyRetryCount = 3 };

    private static FakeMigrationOperations NewFs()
    {
        var fs = new FakeMigrationOperations();
        fs.AddTree(Src,
            (@"Application\Doubao.exe", 1000),
            (@"User Data\Profile 3\DIPS", 4096),
            (@"User Data\Profile 3\DIPS-wal", 100),
            (@"User Data\Profile 3\Cache\No_Vary_Search\journal.baj", 50),
            (@"User Data\Local State", 20));
        return fs;
    }

    private static MigrationItem Item() => new()
    {
        DisplayName = "Doubao", SourcePath = Src, TargetPath = Dst, Risk = RiskLevel.Medium, UserConfirmed = true, EstimatedBytes = 5266,
    };

    private static (MigrationEngine, MemoryLog) Engine(FakeMigrationOperations fs)
    {
        var log = new MemoryLog();
        return (new MigrationEngine(fs, NullJournalStore.Instance, log, null, () => new DateTime(2026, 11, 3, 22, 0, 0)), log);
    }

    private static void AssertSourceIntactAndNoJunction(FakeMigrationOperations fs)
    {
        Assert.False(fs.IsReparsePoint(Src));
        Assert.Contains(Src, fs.Dirs);
        Assert.True(fs.Files.ContainsKey(Src + @"\Application\Doubao.exe"));
        Assert.DoesNotContain(fs.Files.Keys, k => k.StartsWith(@"E:\", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(fs.Dirs, d => d.Contains(".cdm-backup-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TwoFilesChangedAfterManifest_RecopyThenPasses()
    {
        var fs = NewFs();
        // 清单生成后、复制前，应用最后一次刷盘改变了两个文件的大小，然后停止写入（与实测报错一致）
        fs.AfterManifest = () => { fs.Files[Wal] = 8240; fs.Files[Journal] = 77; };
        var (engine, log) = Engine(fs);

        var r = engine.ExecuteItem(Item(), Opts);

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Equal(1, fs.CopyFilesCalls);
        Assert.Equal(8240, fs.Files[Dst + @"\User Data\Profile 3\DIPS-wal"]);
        Assert.Contains(r.Steps, s => s.Step == MigrationStep.Verify && s.Status == StepStatus.Failed && s.Detail!.Contains("大小不一致 2"));
        Assert.Contains(r.Steps, s => s.Step == MigrationStep.Verify && s.Status == StepStatus.Succeeded && s.Detail!.Contains("补拷"));
        // 日志逐项说明了按源当前状态更新
        Assert.Contains(log.Lines, l => l.Message.Contains("DIPS-wal") && l.Message.Contains("100") && l.Message.Contains("8240"));
        Assert.Contains(log.Lines, l => l.Message.Contains("[可变]"));
        Assert.True(fs.IsReparsePoint(Src));
    }

    [Fact]
    public void MissingFileAfterCopy_RecopyThenPasses()
    {
        var fs = NewFs();
        fs.DropFileDuringCopy = true;
        var (engine, _) = Engine(fs);
        var r = engine.ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Equal(1, fs.CopyFilesCalls);
    }

    [Fact]
    public void FileDeletedByAppAfterManifest_IsLoggedAndDroppedFromManifest()
    {
        var fs = NewFs();
        fs.AfterManifest = () => fs.Files.Remove(Journal);
        var (engine, log) = Engine(fs);
        var r = engine.ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains(log.Lines, l => l.Message.Contains("journal.baj") && l.Message.Contains("源中已不存在"));
    }

    [Fact]
    public void VolatileStillChanging_WithBackgroundProcess_FailsClearlyAndRollsBack()
    {
        var fs = NewFs();
        fs.AfterManifest = () => fs.Files[Wal] = 500;
        // 复制后后台进程被识别出来，且无法关闭；WAL 仍在被写入
        fs.AfterCopyTree = () =>
        {
            fs.ProcessesCloseable = false;
            fs.Processes.Add(new ProcessRef(4321, "Doubao", null, "进程名与应用目录一致"));
            fs.ContinuousWriters.Add(Wal);
        };
        var (engine, _) = Engine(fs);

        var r = engine.ExecuteItem(Item(), Opts);

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("Doubao（PID 4321）", r.Message);
        Assert.Contains("退出", r.Message);
        Assert.Contains("任务管理器", r.Message);
        Assert.DoesNotContain("MoveDirectory", fs.Calls);
        AssertSourceIntactAndNoJunction(fs);
    }

    [Fact]
    public void VolatileStillChanging_NoProcessFound_FailsAfterRetries()
    {
        var fs = NewFs();
        fs.AfterManifest = () => fs.Files[Wal] = 500;
        fs.AfterCopyTree = () => fs.ContinuousWriters.Add(Wal);
        var (engine, _) = Engine(fs);

        var r = engine.ExecuteItem(Item(), Opts);

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Equal(3, fs.CopyFilesCalls);
        Assert.Contains("在被写入", r.Message);
        Assert.Contains("DIPS-wal", r.Message);
        Assert.Contains("彻底退出「Doubao」", r.Message);
        AssertSourceIntactAndNoJunction(fs);
    }

    [Fact]
    public void ProcessStillHoldingFilesAfterRename_RollsBack()
    {
        var fs = NewFs();
        fs.AfterMove = () => fs.Processes.Add(new ProcessRef(77, "msedgewebview2", null, "锁定文件"));
        var (engine, _) = Engine(fs);
        var r = engine.ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("msedgewebview2（PID 77）", r.Message);
        AssertSourceIntactAndNoJunction(fs);
    }

    [Fact]
    public void RetryCountZero_KeepsOldStrictBehaviour()
    {
        var fs = NewFs();
        fs.AfterManifest = () => fs.Files[Wal] = 8240;
        var (engine, _) = Engine(fs);
        var r = engine.ExecuteItem(Item(), Opts with { VerifyRetryCount = 0 });
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Equal(0, fs.CopyFilesCalls);
        AssertSourceIntactAndNoJunction(fs);
    }
}

public class VolatileFilesTests
{
    [Theory]
    [InlineData(@"User Data\Profile 3\DIPS-wal", true)]
    [InlineData(@"User Data\Profile 3\Cache\No_Vary_Search\journal.baj", true)]
    [InlineData(@"User Data\Default\History-journal", true)]
    [InlineData(@"User Data\Default\Local Storage\leveldb\000123.log", true)]
    [InlineData(@"User Data\Default\Local Storage\leveldb\LOCK", true)]
    [InlineData(@"User Data\Default\Local Storage\leveldb\MANIFEST-000001", true)]
    [InlineData(@"User Data\Local State", true)]
    [InlineData(@"EBWebView\Default\Cookies", true)]
    [InlineData(@"Application\Doubao.exe", false)]
    [InlineData(@"Application\resources\app.asar", false)]
    [InlineData(@"logs\main.log", false)]          // 普通 .log 不在 User Data/Cache 路径下，不算可变
    [InlineData(@"User Data\Default\Extensions\abc\1.0\manifest.json", false)]
    public void Classifies(string rel, bool expected) => Assert.Equal(expected, VolatileFiles.IsVolatile(rel));

    [Theory]
    [InlineData("Doubao", @"C:\Users\hollis\AppData\Local\Doubao", true)]
    [InlineData("doubao", @"C:\Users\hollis\AppData\Local\Doubao", true)]
    [InlineData("DoubaoUpdate", @"C:\Users\hollis\AppData\Local\Doubao", true)]
    [InlineData("Code", @"C:\Users\hollis\AppData\Local\Programs\Microsoft VS Code", true)]
    [InlineData("explorer", @"C:\Users\hollis\AppData\Local\explorer", false)]
    [InlineData("svchost", @"C:\Users\hollis\AppData\Local\Doubao", false)]
    [InlineData("chrome", @"C:\Users\hollis\AppData\Local\Doubao", false)]
    [InlineData("App", @"C:\Users\hollis\AppData\Local\App", false)] // 目录名太短不按名称匹配
    [InlineData("wpscloudsvr", @"C:\Users\hollis\AppData\Roaming\kingsoft", true)]
    [InlineData("wps", @"C:\Users\hollis\AppData\Roaming\kingsoft", true)]
    [InlineData("promecefpluginhost", @"C:\Users\hollis\AppData\Roaming\kingsoft", true)]
    [InlineData("ksolaunch", @"C:\Users\hollis\AppData\Roaming\Kingsoft", true)]
    [InlineData("wpscloudsvr", @"C:\Program Files\Kingsoft\WPS Office", true)]
    [InlineData("chrome", @"C:\Users\hollis\AppData\Roaming\kingsoft", false)]
    [InlineData("AndrowsSvr", @"C:\Users\WK\AppData\Roaming\Tencent", true)]
    [InlineData("AndrowsAssistSvc", @"C:\Users\WK\AppData\Roaming\Tencent", true)]
    [InlineData("AndrowsSvr", @"C:\Users\WK\AppData\Roaming\Tencent\Androws", true)]
    [InlineData("TxAndroidContainer", @"C:\Users\WK\AppData\Roaming\Tencent", true)]
    [InlineData("AppMarket", @"C:\Users\WK\AppData\Roaming\Tencent\Androws", true)]
    [InlineData("chrome", @"C:\Users\WK\AppData\Roaming\Tencent", false)]
    [InlineData("chrome", @"C:\Users\WK\AppData\Local\Google", true)]
    [InlineData("GoogleCrashHandler64", @"C:\Users\WK\AppData\Local\Google", true)]
    [InlineData("GoogleUpdate", @"C:\Users\WK\AppData\Local\Google\Chrome", true)]
    [InlineData("msedge", @"C:\Users\WK\AppData\Local\Microsoft\Edge", true)]
    [InlineData("msedgewebview2", @"C:\Users\WK\AppData\Local\Microsoft\Edge", true)]
    [InlineData("chrome", @"C:\Users\WK\AppData\Local\Microsoft\Edge", false)]
    public void LikelyAppProcess(string proc, string dir, bool expected) =>
        Assert.Equal(expected, KnownAppProcesses.IsLikelyAppProcess(proc, dir));

    [Theory]
    [InlineData(@"C:\Users\hollis\AppData\Roaming\kingsoft", true)]
    [InlineData(@"C:\Users\hollis\AppData\Local\Doubao", false)]
    public void WpsFamilyDetection(string dir, bool expected) =>
        Assert.Equal(expected, KnownAppServices.LooksLikeWpsFamily(dir));

    [Fact]
    public void WpsServicePatterns_MatchCloudServiceNames()
    {
        var pats = KnownAppServices.PatternsFor(@"C:\Users\hollis\AppData\Roaming\kingsoft");
        Assert.True(KnownAppServices.Matches("wpscloudsvr", "WPS云服务", pats));
        Assert.True(KnownAppServices.Matches("KingsoftOfficeUpdate", "Kingsoft Office Update", pats));
        Assert.False(KnownAppServices.Matches("Spooler", "Print Spooler", pats));
    }

    [Theory]
    [InlineData(@"C:\Users\WK\AppData\Roaming\Tencent", true)]
    [InlineData(@"C:\Users\WK\AppData\Roaming\Tencent\Androws", true)]
    [InlineData(@"C:\Users\hollis\AppData\Local\Doubao", false)]
    public void TencentIsNotWpsFamily(string dir, bool related)
    {
        Assert.False(KnownAppServices.LooksLikeWpsFamily(dir));
        var frags = KnownAppServices.ImagePathFragmentsFor(dir);
        if (related) Assert.Contains(@"\Tencent\Androws\", frags, StringComparer.OrdinalIgnoreCase);
        else Assert.Empty(frags);
    }

    [Fact]
    public void AndrowsService_MatchesByImagePathEvenWhenNameDiffers()
    {
        var dir = @"C:\Users\WK\AppData\Roaming\Tencent";
        var pats = KnownAppServices.PatternsFor(dir);
        var frags = KnownAppServices.ImagePathFragmentsFor(dir);
        var image = @"D:\Program Files\Tencent\Androws\Application\1.2.3\AndrowsSvr.exe";
        Assert.True(KnownAppServices.Matches("SomeOddName", "Tencent Androws", pats, image, frags));
        Assert.False(KnownAppServices.Matches("Spooler", "Print Spooler", pats, @"C:\Windows\System32\spoolsv.exe", frags));
        Assert.True(KnownAppServices.Matches("AndrowsSvr", "Androws Service", pats));
    }
}
