using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

public class ServiceHostTests
{
    [Fact]
    public void Select_SkipsSvchostSharedHost_AndProtected_AndMultiServicePid()
    {
        var holders = new[]
        {
            new ProcessRef(10, "AndrowsSvr", @"D:\Program Files\Tencent\Androws\AndrowsSvr.exe", "lock", @"C:\Users\WK\AppData\Roaming\Tencent\Androws\db\a.db"),
            new ProcessRef(20, "svchost", @"C:\Windows\System32\svchost.exe", "lock"),
            new ProcessRef(30, "MsMpEng", @"C:\Program Files\Windows Defender\MsMpEng.exe", "lock"),
            new ProcessRef(40, "chrome", @"C:\Program Files\Google\Chrome\chrome.exe", "lock"),
            new ProcessRef(50, "OddHost", @"C:\app\host.exe", "lock"),
        };
        var svcs = new[]
        {
            new ServiceRef("AndrowsSvr", "Androws", "Running", 10),
            new ServiceRef("SysMain", "SysMain", "Running", 20),
            new ServiceRef("WinDefend", "Windows Defender", "Running", 30),
            new ServiceRef("SharedA", "A", "Running", 50),
            new ServiceRef("SharedB", "B", "Running", 50),
        };
        var sel = ServiceHostMatcher.Select(holders, svcs);
        Assert.Single(sel);
        Assert.Equal(10, sel[0].Process.Pid);
        Assert.Equal("AndrowsSvr", sel[0].Service.ServiceName);
    }

    [Fact]
    public void StoppedLogLine_UsesHeldPath()
    {
        var match = new ServiceHostMatch(
            new ProcessRef(10, "AndrowsSvr", @"D:\AndrowsSvr.exe", "lock", @"C:\Users\WK\AppData\Roaming\Tencent\Androws\db\a.db-wal"),
            new ServiceRef("AndrowsSvr", "Androws", "Running", 10));
        var line = ServiceHostMatcher.StoppedLogLine(match);
        Assert.Equal("发现 AndrowsSvr(PID 10) 占用 C:\\Users\\WK\\AppData\\Roaming\\Tencent\\Androws\\db\\a.db-wal，属于服务 Androws(AndrowsSvr)，已临时停止", line);
    }

    [Fact]
    public void DescribeDetailed_IncludesHeldPath()
    {
        var text = MigrationEngine.DescribeDetailed(new[]
        {
            new ProcessRef(10, "AndrowsSvr", @"D:\AndrowsSvr.exe", "lock", @"C:\Users\WK\AppData\Roaming\Tencent\Androws\db\a.db"),
        });
        Assert.Contains("AndrowsSvr", text);
        Assert.Contains("PID 10", text);
        Assert.Contains(@"D:\AndrowsSvr.exe", text);
        Assert.Contains("占用 ", text);
        Assert.Contains(@"a.db", text);
    }

    [Fact]
    public void Occupancy_StopsDedicatedService_InsteadOfOnlyKilling()
    {
        const string src = @"C:\Users\WK\AppData\Roaming\Tencent";
        const string dst = @"E:\CDriveMigrator\C\Users\WK\AppData\Roaming\Tencent";
        var fs = new FakeMigrationOperations();
        fs.AddTree(src, (@"Androws\db\a.db", 1000));
        fs.Processes.Add(new ProcessRef(200, "AndrowsSvr", @"D:\Program Files\Tencent\Androws\Application\1.0\AndrowsSvr.exe", "lock",
            src + @"\Androws\db\a.db"));
        fs.ServicesByPid.Add(new ServiceRef("AndrowsSvr", "Androws", "Running", 200));
        // 杀掉进程但服务仍运行会拉起新 PID——与 WPS 同类问题
        fs.RespawnWhileServiceRunning = true;
        // Respawn 只看 RelatedServices，把同一服务也放入以便验证「只杀会复活」被「停服务」阻断
        fs.RelatedServices.Add(new ServiceRef("AndrowsSvr", "Androws", "Running", 200));

        var log = new MemoryLog();
        var engine = new MigrationEngine(fs, NullJournalStore.Instance, log, null, () => new DateTime(2026, 11, 12, 10, 0, 0));
        var item = new MigrationItem
        {
            DisplayName = "Tencent", SourcePath = src, TargetPath = dst, Risk = RiskLevel.Medium, EstimatedBytes = 1000, UserConfirmed = true,
        };
        var r = engine.ExecuteItem(item, new MigrationOptions
        {
            SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0,
            AllowCloseProcesses = true, AllowForceKill = true, AllowStopRelatedServices = false, ProcessStopRounds = 3,
        });
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains("StopServices", fs.Calls);
        Assert.Contains(fs.ServiceCalls, c => c == "Stop:AndrowsSvr");
        Assert.Contains(fs.ServiceCalls, c => c == "Start:AndrowsSvr");
        Assert.Contains(log.Lines, l => l.Message.Contains("属于服务") && l.Message.Contains("已临时停止") && l.Message.Contains("AndrowsSvr"));
        Assert.Contains(log.Lines, l => l.Message.Contains("a.db"));
    }
}
