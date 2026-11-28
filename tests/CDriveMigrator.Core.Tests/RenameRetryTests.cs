using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

public class RenameRetryTests
{
    private const string Src = @"C:\Users\hollis\AppData\Roaming\Tencent";
    private const string Dst = @"E:\CDriveMigrator\C\Users\hollis\AppData\Roaming\Tencent";
    private static readonly DateTime Now = new(2026, 11, 6, 12, 0, 0);

    private static FakeMigrationOperations NewFs()
    {
        var fs = new FakeMigrationOperations();
        var files = new[] { (@"WeChat\config.ini", 100L), (@"QQ\data.dat", 200L) };
        fs.AddTree(Src, files);
        return fs;
    }

    private static MigrationItem Item() => new()
    {
        DisplayName = "Tencent", SourcePath = Src, TargetPath = Dst,
        Risk = RiskLevel.Medium, EstimatedBytes = 300, UserConfirmed = true,
    };

    private static MigrationEngine Engine(FakeMigrationOperations fs) =>
        new(fs, NullJournalStore.Instance, new MemoryLog(), null, () => Now);

    private static readonly MigrationOptions Opts = new()
    {
        SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0,
        RenameRetryCount = 6, RenameRetryDelayMilliseconds = 0,
        AllowCloseProcesses = true, AllowForceKill = true,
    };

    [Fact]
    public void MoveFailsFewTimes_ThenSucceeds_AfterClearReadOnly()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 3;

        var r = Engine(fs).ExecuteItem(Item(), Opts);

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.True(fs.ClearReadOnlyCalls >= 1);
        Assert.Equal(0, fs.MoveFailTimesRemaining);
        Assert.True(fs.Calls.Count(c => c == "MoveDirectory") >= 4); // 3 fail + 1 ok
        Assert.True(fs.IsReparsePoint(Src));
    }

    [Fact]
    public void LockingProcess_ForceClosed_ThenRenameSucceeds()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 1;
        fs.ProcessToAddOnMoveFail = new ProcessRef(4242, "QQ", @"C:\Program Files\Tencent\QQ\QQ.exe", "lock");

        var r = Engine(fs).ExecuteItem(Item(), Opts with { AllowForceKill = true });

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains(fs.Calls, c => c == "CloseProcesses:force");
        Assert.Empty(fs.Processes);
        Assert.True(fs.IsReparsePoint(Src));
    }

    [Fact]
    public void UnkillableProcess_AppearsInError_WithNamePidAndImage()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 8;
        fs.ProcessesCloseable = false;
        fs.ProcessToAddOnMoveFail = new ProcessRef(777, "SomeApp", @"D:\Apps\SomeApp\app.exe", "lock");

        var r = Engine(fs).ExecuteItem(Item(), Opts with { AllowForceKill = true, RenameRetryCount = 3 });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("SomeApp", r.Message);
        Assert.Contains("777", r.Message);
        Assert.Contains(@"D:\Apps\SomeApp\app.exe", r.Message);
        Assert.Contains("句柄", r.Message);
        Assert.False(fs.IsReparsePoint(Src));
    }

    [Fact]
    public void ProtectedSystemProcess_IsNotKilled_AndListedInError()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 5;
        fs.HonorKillProtection = true;
        // 多个受保护进程：在首次 Move 失败时一并注入
        fs.ProcessToAddOnMoveFail = new ProcessRef(4, "lsass", @"C:\Windows\System32\lsass.exe", "lock");
        fs.AfterCloseProcesses = null;
        var r = Engine(fs).ExecuteItem(Item(), Opts with { AllowForceKill = true, RenameRetryCount = 2 });

        // 仅 lsass 时：others 为空，不调用 CloseProcesses:force 杀它；最终错误应列出
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("lsass", r.Message);
        Assert.Contains("4", r.Message);
        Assert.Contains(fs.Processes, p => p.Name == "lsass");
        Assert.False(fs.IsReparsePoint(Src));

        // 再测 explorer / MsMpEng 分类（不杀）
        Assert.True(KnownAppProcesses.IsProtectedFromKill("explorer"));
        Assert.True(KnownAppProcesses.IsProtectedFromKill("MsMpEng"));
        Assert.False(KnownAppProcesses.IsProtectedFromKill("QQ"));
    }

    [Fact]
    public void AccessDenied_NoProcessFound_MentionsAntivirusOrIndexer()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 10;
        // no processes

        var r = Engine(fs).ExecuteItem(Item(), Opts with { RenameRetryCount = 3 });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("杀毒", r.Message);
        Assert.Contains("索引", r.Message);
        Assert.Contains("受控文件夹访问", r.Message);
        Assert.True(fs.ClearReadOnlyCalls >= 1);
    }

    [Theory]
    [InlineData("lsass", true)]
    [InlineData("csrss", true)]
    [InlineData("explorer", true)]
    [InlineData("MsMpEng", true)]
    [InlineData("QQ", false)]
    [InlineData("WeChatAppEx", false)]
    public void KillProtectionClassification(string name, bool protectedFromKill) =>
        Assert.Equal(protectedFromKill, KnownAppProcesses.IsProtectedFromKill(name));

    private static MigrationEngine Engine(FakeMigrationOperations fs, IHandleOccupancyScanner? scanner, MemoryLog? log = null) =>
        new(fs, NullJournalStore.Instance, log ?? new MemoryLog(), null, () => Now, scanner);

    [Fact]
    public void DeepScan_FindsHolderWhenRestartManagerEmpty_ForceKillThenRenameSucceeds()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 1; // 第一次拒绝访问，深度查找后结束进程，再 Move 成功
        var log = new MemoryLog();
        var scanner = new FakeHandleScanner
        {
            Occupants =
            {
                new HandleOccupant(5555, "WeChatAppEx", @"C:\Program Files\Tencent\WeChat\WeChatAppEx.exe",
                    Src + @"\WeChat\config.ini", 3),
            },
        };

        var r = Engine(fs, scanner, log).ExecuteItem(Item(), Opts with { AllowForceKill = true });

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Equal(1, scanner.Calls);
        Assert.Contains(scanner.Directories, d => d.Contains("Tencent", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(fs.Calls, c => c == "CloseProcesses:force");
        Assert.True(fs.IsReparsePoint(Src));
        Assert.Contains(log.Lines, l => l.Message.Contains("深度查找占用：发现 1 个进程占用") &&
                                       l.Message.Contains("WeChatAppEx") &&
                                       l.Message.Contains("5555") &&
                                       l.Message.Contains("WeChatAppEx.exe") &&
                                       l.Message.Contains("config.ini"));
    }

    [Fact]
    public void DeepScan_ProtectedExplorer_IsNotKilled_AndErrorListsHint()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 5;
        fs.HonorKillProtection = true;
        var scanner = new FakeHandleScanner
        {
            Occupants =
            {
                new HandleOccupant(1234, "explorer", @"C:\Windows\explorer.exe", Src, 2),
            },
        };

        var r = Engine(fs, scanner).ExecuteItem(Item(), Opts with { AllowForceKill = true, RenameRetryCount = 2 });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.True(scanner.Calls >= 1);
        Assert.DoesNotContain(fs.Calls, c => c == "CloseProcesses:force");
        Assert.Contains("explorer", r.Message);
        Assert.Contains("1234", r.Message);
        Assert.Contains("资源管理器", r.Message);
        Assert.Contains("窗口", r.Message);
        Assert.False(fs.IsReparsePoint(Src));
    }

    [Fact]
    public void DeepScan_ProtectedMsMpEng_ErrorSuggestsDefenderCfa()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 5;
        var scanner = new FakeHandleScanner
        {
            Occupants =
            {
                new HandleOccupant(888, "MsMpEng", @"C:\Program Files\Windows Defender\MsMpEng.exe", Src + @"\x.dat", 1),
            },
        };

        var r = Engine(fs, scanner).ExecuteItem(Item(), Opts with { AllowForceKill = true, RenameRetryCount = 2 });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("MsMpEng", r.Message);
        Assert.Contains("Defender", r.Message);
        Assert.Contains("受控文件夹访问", r.Message);
        Assert.DoesNotContain(fs.Calls, c => c == "CloseProcesses:force");
    }

    [Fact]
    public void DeepScan_HolderFound_WithoutForceKill_ListedInError()
    {
        var fs = NewFs();
        fs.MoveFailTimesRemaining = 8;
        var scanner = new FakeHandleScanner
        {
            Occupants = { new HandleOccupant(4242, "QQ", @"C:\Program Files\Tencent\QQ\QQ.exe", Src, 1) },
        };

        var r = Engine(fs, scanner).ExecuteItem(Item(), Opts with { AllowForceKill = false, AllowCloseProcesses = true, RenameRetryCount = 2 });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("QQ", r.Message);
        Assert.Contains("4242", r.Message);
        Assert.Contains("句柄", r.Message);
        Assert.DoesNotContain(fs.Calls, c => c == "CloseProcesses:force");
        Assert.Contains("强制结束", r.Message);
        Assert.False(fs.IsReparsePoint(Src));
    }
}

internal sealed class FakeHandleScanner : IHandleOccupancyScanner
{
    public List<HandleOccupant> Occupants { get; } = new();
    public int Calls { get; private set; }
    public List<string> Directories { get; } = new();
    public TimeSpan? LastBudget { get; private set; }
    public int SystemHandlesEnumerated { get; set; } = 1000;
    public int FileHandlesConsidered { get; set; } = 200;
    public int OpenProcessFailedCount { get; set; }
    public List<string> OpenProcessFailedNames { get; } = new();

    public HandleScanResult FindOccupants(string directory, TimeSpan budget, CancellationToken ct = default)
    {
        Calls++;
        Directories.Add(directory);
        LastBudget = budget;
        ct.ThrowIfCancellationRequested();
        return new HandleScanResult
        {
            Occupants = Occupants.ToList(),
            SystemHandlesEnumerated = SystemHandlesEnumerated,
            FileHandlesConsidered = FileHandlesConsidered,
            OpenProcessFailedCount = OpenProcessFailedCount,
            OpenProcessFailedNames = OpenProcessFailedNames.ToList(),
        };
    }
}
