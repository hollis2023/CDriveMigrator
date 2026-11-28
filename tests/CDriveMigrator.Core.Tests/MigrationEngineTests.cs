using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

public class MigrationEngineTests
{
    private const string Src = @"C:\Users\alice\.gradle";
    private const string Dst = @"D:\CDM\C\Users\alice\.gradle";
    private static readonly DateTime Now = new(2026, 11, 3, 10, 0, 0);
    private static readonly string Backup = Src + ".cdm-backup-20261103100000";

    private static FakeMigrationOperations NewFs()
    {
        var fs = new FakeMigrationOperations();
        fs.AddTree(Src, (@"caches\a.jar", 100), (@"caches\b.jar", 200), ("gradle.properties", 10));
        return fs;
    }

    private static MigrationItem Item(RiskLevel risk = RiskLevel.Low) => new()
    {
        DisplayName = ".gradle", SourcePath = Src, TargetPath = Dst, Risk = risk, EstimatedBytes = 310,
    };

    private static MigrationEngine Engine(FakeMigrationOperations fs, Func<string, RiskAssessment>? reassess = null) =>
        new(fs, NullJournalStore.Instance, new MemoryLog(), reassess, () => Now);

    private static readonly MigrationOptions Opts = new() { SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0 };

    /// <summary>断言回到迁移前：源目录为真实目录、文件齐全、无联接、无备份、无目标副本。</summary>
    private static void AssertPristine(FakeMigrationOperations fs)
    {
        Assert.False(fs.IsReparsePoint(Src));
        Assert.Contains(Src, fs.Dirs);
        Assert.Equal(100, fs.Files[Src + @"\caches\a.jar"]);
        Assert.Equal(3, fs.Files.Keys.Count(k => k.StartsWith(Src + @"\", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(Backup, fs.Dirs);
        Assert.DoesNotContain(fs.Files.Keys, k => k.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Success_FollowsSafeOrder_AndLeavesJunctionPlusBackup()
    {
        var fs = NewFs();
        var r = Engine(fs).ExecuteItem(Item(), Opts);

        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Equal(Backup, r.BackupPath);
        Assert.True(fs.IsReparsePoint(Src));
        Assert.Equal(Dst, fs.GetJunctionTarget(Src));
        Assert.Equal(100, fs.Files[Dst + @"\caches\a.jar"]);
        Assert.Contains(Backup, fs.Dirs); // 默认保留备份

        var order = fs.Calls.Where(c => c is "FindProcesses" or "BuildManifest" or "CopyTree" or "MoveDirectory" or "CreateJunction" or "SmokeTest").Distinct().ToList();
        Assert.Equal(new[] { "FindProcesses", "BuildManifest", "CopyTree", "MoveDirectory", "CreateJunction", "SmokeTest" }, order);
        Assert.Equal(310, r.BytesMoved);
    }

    [Fact]
    public void Success_WithDeleteBackup_RemovesBackup()
    {
        var fs = NewFs();
        var r = Engine(fs).ExecuteItem(Item(), Opts with { DeleteBackupOnSuccess = true });
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.True(r.BackupDeleted);
        Assert.DoesNotContain(Backup, fs.Dirs);
        Assert.DoesNotContain(fs.Files.Keys, k => k.StartsWith(Backup, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("CopyTree")]
    [InlineData("MoveDirectory")]
    [InlineData("CreateJunction")]
    [InlineData("SmokeTest")]
    public void Failure_AtAnyStep_RollsBackCompletely(string failingOp)
    {
        var fs = NewFs();
        fs.FailOn.Add(failingOp);
        var r = Engine(fs).ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains(r.Steps, s => s.Step == MigrationStep.Rollback);
        AssertPristine(fs);
    }

    [Fact]
    public void VerifyMismatch_RollsBack_BeforeTouchingSource()
    {
        var fs = NewFs();
        fs.DropFileDuringCopy = true;
        var r = Engine(fs).ExecuteItem(Item(), Opts with { VerifyRetryCount = 0 });
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("校验失败", r.Message);
        Assert.DoesNotContain("MoveDirectory", fs.Calls);
        AssertPristine(fs);
    }

    [Fact]
    public void BusyProcesses_NotAllowedToClose_FailsWithoutChanges()
    {
        var fs = NewFs();
        fs.Processes.Add(new ProcessRef(1234, "java", Src + @"\bin\java.exe", "test"));
        var r = Engine(fs).ExecuteItem(Item(), Opts with { AllowCloseProcesses = false });
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.DoesNotContain("CopyTree", fs.Calls);
        AssertPristine(fs);
    }

    [Fact]
    public void BusyProcesses_ThatWontClose_Fail()
    {
        var fs = NewFs();
        fs.ProcessesCloseable = false;
        fs.Processes.Add(new ProcessRef(1234, "java", null, "test"));
        var r = Engine(fs).ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("未能自动关闭", r.Message);
        Assert.Contains("任务管理器", r.Message);
        AssertPristine(fs);
    }

    [Fact]
    public void BusyProcesses_Closed_ThenContinues()
    {
        var fs = NewFs();
        fs.Processes.Add(new ProcessRef(1234, "java", null, "test"));
        var r = Engine(fs).ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Contains(fs.Calls, c => c.StartsWith("CloseProcesses"));
    }

    [Fact]
    public void InsufficientSpace_FailsBeforeCopy()
    {
        var fs = NewFs();
        fs.FreeBytes = 100;
        var r = Engine(fs).ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.DoesNotContain("CopyTree", fs.Calls);
        AssertPristine(fs);
    }

    [Fact]
    public void AlreadyJunction_IsRefused()
    {
        var fs = NewFs();
        fs.Junctions[@"C:\Users\alice\.m2"] = @"D:\x";
        var r = Engine(fs).ExecuteItem(Item() with { SourcePath = @"C:\Users\alice\.m2" }, Opts);
        Assert.NotEqual(ItemOutcome.Succeeded, r.Outcome);
        Assert.DoesNotContain("CopyTree", fs.Calls);
    }

    [Fact]
    public void Reassessment_DoNotMigrate_Aborts()
    {
        var fs = NewFs();
        var r = Engine(fs, _ => new RiskAssessment { Level = RiskLevel.DoNotMigrate, Reasons = new[] { "含驱动" } }).ExecuteItem(Item(), Opts);
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Contains("含驱动", r.Message);
        AssertPristine(fs);
    }

    [Fact]
    public void NonEmptyTarget_IsRefused()
    {
        var fs = NewFs();
        fs.AddTree(Dst, ("existing.txt", 1));
        var r = Engine(fs).ExecuteItem(Item(), Opts);
        Assert.NotEqual(ItemOutcome.Succeeded, r.Outcome);
        Assert.True(fs.Files.ContainsKey(Dst + @"\existing.txt")); // 不碰别人的文件
    }

    [Fact]
    public void Restore_CopiesBack_FromTarget()
    {
        var fs = NewFs();
        var engine = Engine(fs);
        var m = engine.ExecuteItem(Item(), Opts);
        // 迁移后程序写入了新文件（只存在于目标盘）
        fs.Files[Dst + @"\new.bin"] = 5;
        var r = engine.Restore(new MigrationRecordRef(m.ItemId, ".gradle", Src, Dst, m.BackupPath), Opts, deleteTargetAfter: true);
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.False(fs.IsReparsePoint(Src));
        Assert.Equal(5, fs.Files[Src + @"\new.bin"]);
        Assert.DoesNotContain(Dst, fs.Dirs);
    }

    [Fact]
    public void Restore_Failure_KeepsJunction()
    {
        var fs = NewFs();
        var engine = Engine(fs);
        var m = engine.ExecuteItem(Item(), Opts with { DeleteBackupOnSuccess = true });
        fs.FailOn.Add("CopyTree");
        var r = engine.Restore(new MigrationRecordRef(m.ItemId, ".gradle", Src, Dst, null), Opts, deleteTargetAfter: true);
        Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
        Assert.Equal(Dst, fs.GetJunctionTarget(Src));
        Assert.Equal(100, fs.Files[Dst + @"\caches\a.jar"]);
    }

    [Fact]
    public void DeleteBackup_OnlyWhenJunctionHealthy_AndNameMatches()
    {
        var fs = NewFs();
        var engine = Engine(fs);
        var m = engine.ExecuteItem(Item(), Opts);

        // 伪造的备份路径（不是 源 + .cdm-backup-）
        var bad = engine.DeleteBackup(new MigrationRecordRef(m.ItemId, "x", Src, Dst, @"C:\Users\alice\Documents"));
        Assert.NotEqual(ItemOutcome.Succeeded, bad.Outcome);

        // 联接被破坏时拒绝删除
        fs.Junctions.Remove(Src);
        var broken = engine.DeleteBackup(new MigrationRecordRef(m.ItemId, "x", Src, Dst, m.BackupPath));
        Assert.NotEqual(ItemOutcome.Succeeded, broken.Outcome);
        Assert.Contains(Backup, fs.Dirs);

        fs.Junctions[Src] = Dst;
        var ok = engine.DeleteBackup(new MigrationRecordRef(m.ItemId, "x", Src, Dst, m.BackupPath));
        Assert.Equal(ItemOutcome.Succeeded, ok.Outcome);
        Assert.DoesNotContain(Backup, fs.Dirs);
    }

    [Fact]
    public void Journal_IsPersisted_AtEveryStep()
    {
        var fs = NewFs();
        var store = new RecordingStore();
        new MigrationEngine(fs, store, null, null, () => Now).ExecuteItem(Item(), Opts);
        Assert.True(store.Saves >= 10);
        Assert.True(store.Manifests >= 1);
    }

    private sealed class RecordingStore : IJournalStore
    {
        public int Saves, Manifests;
        public void Save(MigrationJournal journal) => Saves++;
        public void SaveManifest(Guid itemId, FileManifest manifest) => Manifests++;
    }
}
