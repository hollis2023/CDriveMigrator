using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

public class BackupDeleteRebootTests
{
    private const string Src = @"C:\Users\WK\AppData\Local\Kingsoft";
    private const string Dst = @"D:\CDriveMigrator\C\Users\WK\AppData\Local\Kingsoft";
    private const string Bk = Src + ".cdm-backup-20261112131144";
    private const string Dll = Bk + @"\WPS Office\12.1.0.29161\office6\addons\kdesktopshellext\kdesktopshellext64.dll";

    private static RobustTreeDeleter Deleter(MemoryTreeFs fs, int retries = 3) => new(fs, null, retries, 0, _ => { });

    private static MemoryTreeFs KingsoftBackup() => new MemoryTreeFs().Add(Bk,
        (@"WPS Office\12.1.0.29161\office6\wps.exe", 1000),
        (@"WPS Office\12.1.0.29161\office6\addons\kdesktopshellext\kdesktopshellext64.dll", 200),
        (@"WPS Office\12.1.0.29161\office6\addons\other.dll", 50),
        (@"cache\a", 30));

    [Fact]
    public void DeletesEverything_WhenNothingLocked()
    {
        var fs = KingsoftBackup();
        var r = Deleter(fs).Delete(Bk, scheduleOnReboot: true);
        Assert.True(r.Deleted);
        Assert.Equal(1280, r.FreedBytes);
        Assert.Equal(4, r.FilesDeleted);
        Assert.Empty(fs.Files);
        Assert.Empty(fs.Dirs);
        Assert.Empty(fs.Scheduled);
    }

    [Fact]
    public void ReadOnly_IsClearedAndRetried()
    {
        var fs = KingsoftBackup();
        fs.ReadOnly.Add(Bk + @"\cache\a");
        fs.ReadOnly.Add(Bk + @"\cache");
        var r = Deleter(fs).Delete(Bk, true);
        Assert.True(r.Deleted);
        Assert.Empty(fs.Scheduled);
    }

    [Fact]
    public void TransientLock_SucceedsWithinRetries()
    {
        var fs = KingsoftBackup();
        fs.TransientLocks[Bk + @"\cache\a"] = 2;
        Assert.True(Deleter(fs, retries: 3).Delete(Bk, true).Deleted);
    }

    [Fact]
    public void LockedDll_DeletesRest_ThenSchedulesFileAndParentsDeepestFirst_RootLast()
    {
        var fs = KingsoftBackup();
        fs.Locked[Dll] = DeleteFailureKind.AccessDenied;
        var r = Deleter(fs).Delete(Bk, scheduleOnReboot: true);

        Assert.False(r.Deleted);
        Assert.True(r.PendingRebootComplete);
        Assert.Single(r.LockedFiles);
        Assert.Equal(1080, r.FreedBytes);
        Assert.Equal(200, r.PendingRebootBytes);
        // 除被占用的 DLL 及其父目录链外，其余已删除
        Assert.Equal(new[] { WinPath.Normalize(Dll) }, fs.Files.Keys.ToArray());
        Assert.DoesNotContain(Bk + @"\cache", fs.Dirs);

        var expected = new[]
        {
            Dll,
            Bk + @"\WPS Office\12.1.0.29161\office6\addons\kdesktopshellext",
            Bk + @"\WPS Office\12.1.0.29161\office6\addons",
            Bk + @"\WPS Office\12.1.0.29161\office6",
            Bk + @"\WPS Office\12.1.0.29161",
            Bk + @"\WPS Office",
            Bk,
        }.Select(WinPath.Normalize).ToArray();
        Assert.Equal(expected, fs.Scheduled.ToArray());
        Assert.Equal(expected, r.PendingReboot.ToArray());
    }

    [Fact]
    public void SharingViolation_AlsoScheduled()
    {
        var fs = KingsoftBackup();
        fs.Locked[Bk + @"\cache\a"] = DeleteFailureKind.SharingViolation;
        var r = Deleter(fs).Delete(Bk, true);
        Assert.True(r.PendingRebootComplete);
        Assert.Equal(new[] { Bk + @"\cache\a", Bk + @"\cache", Bk }, fs.Scheduled.ToArray());
    }

    [Fact]
    public void OtherFailure_NotScheduled()
    {
        var fs = KingsoftBackup();
        fs.Locked[Dll] = DeleteFailureKind.AccessDenied;
        fs.Locked[Bk + @"\cache\a"] = DeleteFailureKind.Other;
        var r = Deleter(fs).Delete(Bk, true);
        Assert.False(r.Deleted);
        Assert.False(r.PendingRebootComplete);
        Assert.Single(r.OtherFailures);
        Assert.Empty(fs.Scheduled);
    }

    [Fact]
    public void ScheduleOff_LeavesLockedListOnly_ThenScheduleLater()
    {
        var fs = KingsoftBackup();
        fs.Locked[Dll] = DeleteFailureKind.AccessDenied;
        var d = Deleter(fs);
        var r = d.Delete(Bk, scheduleOnReboot: false);
        Assert.Empty(fs.Scheduled);
        Assert.False(r.PendingRebootComplete);
        var s = d.ScheduleOnReboot(r);
        Assert.True(s.PendingRebootComplete);
        Assert.Equal(7, fs.Scheduled.Count);
    }

    [Fact]
    public void ScheduleFailure_IsReported()
    {
        var fs = KingsoftBackup();
        fs.Locked[Dll] = DeleteFailureKind.AccessDenied;
        fs.ScheduleFails = true;
        var r = Deleter(fs).Delete(Bk, true);
        Assert.False(r.PendingRebootComplete);
        Assert.NotEmpty(r.ScheduleFailures);
        Assert.Contains("登记重启后删除失败", BackupDeleteMessages.Describe(r, Array.Empty<LockHolder>()));
    }

    [Fact]
    public void ReparsePointInside_OnlyLinkRemoved_TargetUntouched()
    {
        var fs = KingsoftBackup();
        fs.Add(@"D:\Elsewhere", ("keep.dat", 5));
        fs.AddDir(Bk + @"\link");
        fs.Reparse.Add(Bk + @"\link");
        var r = Deleter(fs).Delete(Bk, true);
        Assert.True(r.Deleted);
        Assert.Contains(@"D:\Elsewhere\keep.dat", fs.Files.Keys);
    }

    [Theory]
    [InlineData(Bk, true)]
    [InlineData(Dll, true)]
    [InlineData(Src, false)]
    [InlineData(@"C:\Windows\System32\kernel32.dll", false)]
    [InlineData(@"C:\.cdm-backup-1\x", false)]
    [InlineData(@"C:\Users\WK\AppData\Local\Kingsoft.cdm-backup-", false)]
    public void IsInsideBackup(string path, bool expected) => Assert.Equal(expected, CdmBackup.IsInsideBackup(path));

    // ---------------- 消息 ----------------

    [Fact]
    public void Message_ExplorerShellExtension()
    {
        var fs = KingsoftBackup();
        fs.Locked[Dll] = DeleteFailureKind.AccessDenied;
        var r = Deleter(fs).Delete(Bk, true);
        var msg = BackupDeleteMessages.Describe(r, new[] { new LockHolder(4321, "explorer", @"C:\Windows\explorer.exe", Dll, "已加载模块") });
        Assert.Contains("被 explorer.exe 占用（右键菜单扩展），已登记重启后删除；也可在任务管理器中重启 Windows 资源管理器后再点删除", msg);
        Assert.Contains("kdesktopshellext64.dll", msg);
    }

    [Fact]
    public void Message_ShellExtHeuristic_WhenHolderUnknown()
    {
        var fs = KingsoftBackup();
        fs.Locked[Dll] = DeleteFailureKind.AccessDenied;
        var r = Deleter(fs).Delete(Bk, true);
        var msg = BackupDeleteMessages.Describe(r, Array.Empty<LockHolder>());
        Assert.Contains("可能被 explorer.exe 占用（右键菜单扩展）", msg);
        Assert.Contains("已登记重启后删除", msg);
    }

    [Fact]
    public void LockHolder_ProtectedDetection()
    {
        Assert.True(new LockHolder(1, "explorer.exe", null, "x", "句柄").IsProtected);
        Assert.True(new LockHolder(1, "explorer", null, "x", "句柄").IsExplorer);
        Assert.False(new LockHolder(1, "wps", null, "x", "句柄").IsProtected);
    }

    // ---------------- 引擎 ----------------

    private sealed class FakeHolders(params LockHolder[] holders) : ILockedFileHolderFinder
    {
        public int Calls;
        public IReadOnlyList<LockHolder> FindHolders(string root, IReadOnlyList<string> lockedFiles, TimeSpan budget, CancellationToken ct = default)
        {
            Calls++;
            return holders;
        }
    }

    private static (FakeMigrationOperations Ops, MemoryTreeFs Fs) MigratedKingsoft()
    {
        var ops = new FakeMigrationOperations();
        // 备份（C 盘）与目标（D 盘）；原路径为指向目标的联接
        ops.AddTree(Bk,
            (@"WPS Office\12.1.0.29161\office6\wps.exe", 1000),
            (@"WPS Office\12.1.0.29161\office6\addons\kdesktopshellext\kdesktopshellext64.dll", 200));
        ops.AddTree(Dst, (@"WPS Office\12.1.0.29161\office6\wps.exe", 1000),
            (@"WPS Office\12.1.0.29161\office6\addons\kdesktopshellext\kdesktopshellext64.dll", 200));
        ops.Junctions[Src] = Dst;
        return (ops, new MemoryTreeFs(ops.Dirs, ops.Files));
    }

    [Fact]
    public void Engine_DeleteBackup_LockedByExplorer_PendingReboot_NoKill()
    {
        var (ops, fs) = MigratedKingsoft();
        fs.Locked[Dll] = DeleteFailureKind.AccessDenied;
        var holders = new FakeHolders(new LockHolder(4321, "explorer", @"C:\Windows\explorer.exe", Dll, "已加载模块"));
        var engine = new MigrationEngine(ops, backupDeleter: Deleter(fs), holderFinder: holders);
        var id = Guid.NewGuid();
        var r = engine.DeleteBackup(new MigrationRecordRef(id, "Kingsoft", Src, Dst, Bk));

        Assert.Equal(ItemOutcome.PartialSuccess, r.Outcome);
        Assert.True(r.BackupPendingReboot);
        Assert.True(r.IsDone);
        Assert.False(r.BackupDeleted);
        Assert.Equal(1000, r.BytesFreed);
        Assert.Equal(WinPath.Normalize(Bk), r.PendingRebootPaths[^1]);
        Assert.Contains("被 explorer.exe 占用（右键菜单扩展），已登记重启后删除；也可在任务管理器中重启 Windows 资源管理器后再点删除", r.Message);
        Assert.Equal(1, holders.Calls);
        Assert.DoesNotContain(ops.Calls, c => c.StartsWith("CloseProcesses"));
        // 目标完好
        Assert.Contains(Dst + @"\WPS Office\12.1.0.29161\office6\wps.exe", ops.Files.Keys);

        // 记录：BackupPendingReboot + 路径 + 已释放字节；重启后（备份已不存在）启动时改为 BackupDeleted
        var records = new List<MigrationRecord>
        {
            new() { Id = id, DisplayName = "Kingsoft", SourcePath = Src, TargetPath = Dst, BackupPath = Bk, State = RecordState.Migrated },
        };
        var applied = MigrationRecordStore.Apply(records, JobKind.DeleteBackup, new[] { r });
        Assert.Equal(RecordState.BackupPendingReboot, applied[0].State);
        Assert.Equal(r.PendingRebootPaths.Count, applied[0].PendingRebootPaths!.Count);
        Assert.Equal(1000, applied[0].BackupFreedBytes);
        Assert.Equal(Bk, applied[0].ToRef().BackupPath); // 仍可再次点删除

        var (stillThere, changed0) = MigrationRecordStore.ReconcilePendingReboot(applied, _ => true);
        Assert.Equal(0, changed0);
        Assert.Equal(RecordState.BackupPendingReboot, stillThere[0].State);
        var (after, changed) = MigrationRecordStore.ReconcilePendingReboot(applied, _ => false);
        Assert.Equal(1, changed);
        Assert.Equal(RecordState.BackupDeleted, after[0].State);
        Assert.Null(after[0].PendingRebootPaths);
    }

    [Fact]
    public void Engine_DeleteBackup_NoLocks_Succeeds_WithoutHolderLookup()
    {
        var (ops, fs) = MigratedKingsoft();
        var holders = new FakeHolders();
        var engine = new MigrationEngine(ops, backupDeleter: Deleter(fs), holderFinder: holders);
        var r = engine.DeleteBackup(new MigrationRecordRef(Guid.NewGuid(), "Kingsoft", Src, Dst, Bk));
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.True(r.BackupDeleted);
        Assert.False(r.BackupPendingReboot);
        Assert.Equal(0, holders.Calls);
        Assert.DoesNotContain(WinPath.Normalize(Bk), ops.Dirs);
    }

    [Fact]
    public void Engine_DeleteBackup_OtherFailure_IsSkipped_WithFreedBytes()
    {
        var (ops, fs) = MigratedKingsoft();
        fs.Locked[Dll] = DeleteFailureKind.Other;
        var engine = new MigrationEngine(ops, backupDeleter: Deleter(fs));
        var r = engine.DeleteBackup(new MigrationRecordRef(Guid.NewGuid(), "Kingsoft", Src, Dst, Bk));
        Assert.Equal(ItemOutcome.Skipped, r.Outcome);
        Assert.False(r.IsDone);
        Assert.StartsWith("未能完全删除备份", r.Message);
        Assert.Equal(1000, r.BytesFreed);
        Assert.Empty(fs.Scheduled);
    }

    [Fact]
    public void Engine_DeleteBackup_HolderFinderThrows_StillSchedules()
    {
        var (ops, fs) = MigratedKingsoft();
        fs.Locked[Dll] = DeleteFailureKind.SharingViolation;
        var engine = new MigrationEngine(ops, backupDeleter: Deleter(fs), holderFinder: new ThrowingHolders());
        var r = engine.DeleteBackup(new MigrationRecordRef(Guid.NewGuid(), "Kingsoft", Src, Dst, Bk));
        Assert.True(r.BackupPendingReboot);
        Assert.Contains("已登记重启后删除", r.Message);
    }

    private sealed class ThrowingHolders : ILockedFileHolderFinder
    {
        public IReadOnlyList<LockHolder> FindHolders(string root, IReadOnlyList<string> lockedFiles, TimeSpan budget, CancellationToken ct = default)
            => throw new InvalidOperationException("boom");
    }

    // ---------------- 记录与备份页状态 ----------------

    [Fact]
    public void Apply_PendingReboot_ForLeftoverWithoutRecord_AddsRecord()
    {
        var r = new ItemResult
        {
            ItemId = Guid.Empty, DisplayName = "Kingsoft", SourcePath = Src, TargetPath = Dst, BackupPath = Bk,
            Outcome = ItemOutcome.PartialSuccess, BackupPendingReboot = true, PendingRebootPaths = new[] { Dll, Bk }, BytesFreed = 10,
        };
        var applied = MigrationRecordStore.Apply(new List<MigrationRecord>(), JobKind.DeleteBackup, new[] { r });
        Assert.Single(applied);
        Assert.Equal(RecordState.BackupPendingReboot, applied[0].State);
        Assert.NotEqual(Guid.Empty, applied[0].Id);
    }

    [Fact]
    public void Apply_PendingThenDeleted_ClearsPending()
    {
        var id = Guid.NewGuid();
        var recs = new List<MigrationRecord>
        {
            new() { Id = id, DisplayName = "K", SourcePath = Src, TargetPath = Dst, BackupPath = Bk, State = RecordState.BackupPendingReboot, PendingRebootPaths = new[] { Bk } },
        };
        var applied = MigrationRecordStore.Apply(recs, JobKind.DeleteBackup, new[] { new ItemResult { ItemId = id, Outcome = ItemOutcome.Succeeded, BackupPath = Bk } });
        Assert.Equal(RecordState.BackupDeleted, applied[0].State);
        Assert.Null(applied[0].PendingRebootPaths);
    }

    [Fact]
    public void Apply_FailedDelete_DoesNotChangeRecord()
    {
        var id = Guid.NewGuid();
        var recs = new List<MigrationRecord> { new() { Id = id, DisplayName = "K", SourcePath = Src, TargetPath = Dst, BackupPath = Bk, State = RecordState.Migrated } };
        var applied = MigrationRecordStore.Apply(recs, JobKind.DeleteBackup, new[] { new ItemResult { ItemId = id, Outcome = ItemOutcome.Skipped, BackupPath = Bk } });
        Assert.Equal(RecordState.Migrated, applied[0].State);
    }

    [Fact]
    public void LeftoverBackup_ShowsPendingRebootStatus()
    {
        var rec = new MigrationRecord
        {
            Id = Guid.NewGuid(), DisplayName = "K", SourcePath = Src, TargetPath = Dst, BackupPath = Bk,
            State = RecordState.BackupPendingReboot, PendingRebootPaths = new[] { Dll, Bk },
        };
        var found = CdmBackup.FindRecord(new[] { rec }, Bk, Src);
        Assert.Same(rec, found);
        var ev = CdmBackup.Evaluate(Bk, new DirectoryStats { TotalBytes = 200, FileCount = 1 }, Dst, true,
            new DirectoryStats { TotalBytes = 1200, FileCount = 2 }, rec);
        Assert.True(ev.PendingReboot);
        Assert.StartsWith("重启后删除", ev.StatusText);
        Assert.Equal(2, ev.PendingRebootCount);
    }

    [Fact]
    public void JsonRoundTrip_PendingRebootState()
    {
        var rec = new MigrationRecord
        {
            Id = Guid.NewGuid(), DisplayName = "K", SourcePath = Src, TargetPath = Dst, BackupPath = Bk,
            State = RecordState.BackupPendingReboot, PendingRebootPaths = new[] { Dll }, BackupFreedBytes = 5,
        };
        var json = JobFiles.Serialize(new List<MigrationRecord> { rec });
        Assert.Contains("\"BackupPendingReboot\"", json);
        var back = JobFiles.Deserialize<List<MigrationRecord>>(json)!;
        Assert.Equal(RecordState.BackupPendingReboot, back[0].State);
        Assert.Equal(Dll, back[0].PendingRebootPaths![0]);
        // 旧版 records.json（没有新字段）仍可读取
        var old = JobFiles.Deserialize<List<MigrationRecord>>("[{\"Id\":\"" + Guid.NewGuid() + "\",\"DisplayName\":\"a\",\"SourcePath\":\"C:\\\\a\",\"TargetPath\":\"D:\\\\a\",\"State\":\"Migrated\"}]")!;
        Assert.Null(old[0].PendingRebootPaths);
    }
}
