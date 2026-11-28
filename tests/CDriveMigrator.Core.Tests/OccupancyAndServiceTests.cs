using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

/// <summary>WPS/Kingsoft 占用：杀后新 PID、需先停服务、有限轮次失败与服务恢复。</summary>
public class OccupancyAndServiceTests
{
    private const string Src = @"C:\Users\hollis\AppData\Roaming\kingsoft";
    private const string Dst = @"E:\CDriveMigrator\C\Users\hollis\AppData\Roaming\kingsoft";
    private static readonly DateTime Now = new(2026, 11, 5, 10, 0, 0);

    private static FakeMigrationOperations NewFs()
    {
        var fs = new FakeMigrationOperations();
        fs.AddTree(Src, (@"office6\data.dat", 1000), (@"office6\cfg.ini", 20));
        return fs;
    }

    private static MigrationItem Item() => new()
    {
        DisplayName = "kingsoft", SourcePath = Src, TargetPath = Dst, Risk = RiskLevel.Medium, EstimatedBytes = 1020, UserConfirmed = true,
    };

    private static MigrationEngine Engine(FakeMigrationOperations fs) =>
        new(fs, NullJournalStore.Instance, new MemoryLog(), null, () => Now);

    private static readonly MigrationOptions Opts = new()
    {
        SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0,
        AllowCloseProcesses = true, AllowForceKill = true, AllowStopRelatedServices = true, ProcessStopRounds = 3,
    };

    [Fact]
    public void KillThenNewPid_StopsService_ThenPasses()
    {
        var fs = NewFs();
        fs.Processes.Add(new ProcessRef(100, "wpscloudsvr", null, "test"));
        fs.RelatedServices.Add(new ServiceRef("wpscloudsvr", "WPS云服务", "Running"));
        fs.RespawnWhileServiceRunning = true;
        fs.NextRespawnPid = 200;

        var r = Engine(fs).ExecuteItem(Item(), Opts);

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains(fs.Calls, c => c.StartsWith("CloseProcesses"));
        Assert.Contains("StopServices", fs.Calls);
        Assert.Contains("StartServices", fs.Calls); // 成功后恢复
        Assert.Contains(fs.ServiceCalls, c => c == "Stop:wpscloudsvr");
        Assert.Contains(fs.ServiceCalls, c => c == "Start:wpscloudsvr");
        Assert.Equal("Running", fs.RelatedServices[0].Status);
        // 至少关过一轮原 PID，且因服务停掉后不再无限 respawn
        Assert.True(fs.Calls.Count(c => c.StartsWith("CloseProcesses")) >= 1);
    }

    [Fact]
    public void RespawnWithoutStoppingService_FailsAfterRounds_WithServicesHint()
    {
        var fs = NewFs();
        fs.Processes.Add(new ProcessRef(100, "wpscloudsvr", null, "test"));
        fs.RelatedServices.Add(new ServiceRef("wpscloudsvr", "WPS云服务", "Running"));
        fs.RespawnWhileServiceRunning = true;
        // 不允许停服务 → 每轮关闭后都 respawn
        var r = Engine(fs).ExecuteItem(Item(), Opts with { AllowStopRelatedServices = false, ProcessStopRounds = 3 });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("services.msc", r.Message);
        Assert.Contains("WPS", r.Message);
        Assert.DoesNotContain("StopServices", fs.Calls);
        Assert.DoesNotContain("CopyTree", fs.Calls);
        Assert.False(fs.IsReparsePoint(Src));
    }

    [Fact]
    public void SoftCloseThenNewPid_WithoutForce_FailsWithForceHint()
    {
        var fs = NewFs();
        fs.Processes.Add(new ProcessRef(100, "wps", null, "test"));
        // 关闭后手动注入新 PID（不依赖服务）
        fs.AfterCloseProcesses = () =>
        {
            if (fs.Processes.Count == 0)
                fs.Processes.Add(new ProcessRef(555, "wpscloudsvr", null, "respawn"));
        };

        var r = Engine(fs).ExecuteItem(Item(), Opts with { AllowForceKill = false, AllowStopRelatedServices = false });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("新的占用进程", r.Message);
        Assert.Contains("强制结束", r.Message);
        Assert.Contains("CloseProcesses:soft", fs.Calls);
    }

    [Fact]
    public void ServiceStopFailureStillOccupied_FailsClearly()
    {
        var fs = NewFs();
        fs.Processes.Add(new ProcessRef(100, "promecefpluginhost", null, "test"));
        fs.RelatedServices.Add(new ServiceRef("wpscloudsvr", "WPS云服务", "Running"));
        fs.RespawnWhileServiceRunning = true;
        // StopServices 会成功并把 Status 改为 Stopped，从而停止 respawn——改为：停服务后仍有进程且 force 也无法清（ProcessesCloseable=false）
        fs.ProcessesCloseable = false;

        var r = Engine(fs).ExecuteItem(Item(), Opts with { ProcessStopRounds = 2 });

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.True(r.Message.Contains("未能自动关闭") || r.Message.Contains("仍有进程占用") || r.Message.Contains("promecefpluginhost"));
        // 回滚后仍尝试恢复服务
        Assert.Contains("StartServices", fs.Calls);
    }

    [Fact]
    public void ServicesRestoredAfterRollback()
    {
        var fs = NewFs();
        fs.Processes.Add(new ProcessRef(100, "wps", null, "test"));
        fs.RelatedServices.Add(new ServiceRef("KingsoftWPS", "WPS Office Service", "Running"));
        // 关掉进程并停服务后，在复制阶段失败
        fs.FailOn.Add("CopyTree");

        var r = Engine(fs).ExecuteItem(Item(), Opts);

        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("StopServices", fs.Calls);
        Assert.Contains("StartServices", fs.Calls);
        Assert.Equal("Running", fs.RelatedServices[0].Status);
    }

    [Fact]
    public void HolderPidIsDedicatedService_StopsServiceInsteadOfOnlyKilling()
    {
        var src = @"C:\Users\WK\AppData\Roaming\Tencent";
        var dst = @"E:\CDriveMigrator\C\Users\WK\AppData\Roaming\Tencent";
        var fs = new FakeMigrationOperations();
        fs.AddTree(src, (@"Androws\db\a.db", 1000));
        var held = src + @"\Androws\db\a.db-wal";
        fs.Processes.Add(new ProcessRef(4400, "AndrowsSvr", @"D:\Program Files\Tencent\Androws\Application\1.0\AndrowsSvr.exe", "lock", held));
        fs.ServicesByPid.Add(new ServiceRef("AndrowsSvr", "Androws Service", "Running", 4400));
        fs.RespawnWhileServiceRunning = true; // 只看 RelatedServices，不会在停掉 Hosted 后误复活

        var item = new MigrationItem { DisplayName = "Tencent", SourcePath = src, TargetPath = dst, Risk = RiskLevel.Medium, EstimatedBytes = 1000, UserConfirmed = true };
        var r = Engine(fs).ExecuteItem(item, Opts);

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains("StopServices", fs.Calls);
        Assert.Contains(fs.ServiceCalls, c => c == "Stop:AndrowsSvr");
        Assert.Contains(fs.ServiceCalls, c => c == "Start:AndrowsSvr");
        Assert.Contains("FindServicesByPids", fs.Calls);
        // 失败信息路径：构造一个拒绝关闭的用例看文案
    }

    [Fact]
    public void BusyMessage_IncludesHeldFilePath()
    {
        var procs = new[] { new ProcessRef(4400, "AndrowsSvr", @"D:\Program Files\Tencent\Androws\AndrowsSvr.exe", "lock", @"C:\Users\WK\AppData\Roaming\Tencent\Androws\db\foo.db-wal") };
        var msg = MigrationEngine.BusyMessage(@"C:\Users\WK\AppData\Roaming\Tencent", procs, "目录正被使用", Opts);
        Assert.Contains("AndrowsSvr", msg);
        Assert.Contains("foo.db-wal", msg);
        Assert.Contains("占用", msg);
    }
}
