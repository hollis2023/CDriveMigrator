using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Risk;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Tests;

public class CdmBackupTests
{
    [Theory]
    [InlineData(@"C:\Users\WK\AppData\Local\Kingsoft.cdm-backup-20261112100000", @"C:\Users\WK\AppData\Local\Kingsoft", "20261112100000")]
    [InlineData(@"C:\Users\WK\AppData\Roaming\kingsoft.cdm-backup-20261105093000", @"C:\Users\WK\AppData\Roaming\kingsoft", "20261105093000")]
    [InlineData(@"C:\Users\WK\AppData\Local\NetEase.cdm-backup-20260101000000", @"C:\Users\WK\AppData\Local\NetEase", "20260101000000")]
    [InlineData(@"C:\Users\WK\AppData\Roaming\OpenAI.cdm-backup-20261231235959", @"C:\Users\WK\AppData\Roaming\OpenAI", "20261231235959")]
    public void TryParse_RecognizesMakeBackupPath(string backup, string original, string stamp)
    {
        Assert.True(CdmBackup.IsBackupDirectory(backup));
        Assert.True(CdmBackup.TryParse(backup, out var o, out var s));
        Assert.Equal(WinPath.Normalize(original), o);
        Assert.Equal(stamp, s);
        Assert.Equal(backup, MigrationEngine.MakeBackupPath(original, DateTime.ParseExact(stamp, "yyyyMMddHHmmss", null)));
    }

    [Theory]
    [InlineData(@"C:\Users\WK\AppData\Local\Kingsoft")]
    [InlineData(@"C:\Users\WK\AppData\Local\Kingsoft.backup")]
    [InlineData(@"C:\Users\WK\AppData\Local\cdm-backup-20261112")]
    [InlineData("")]
    public void TryParse_RejectsNonBackup(string path)
    {
        Assert.False(CdmBackup.IsBackupDirectory(path));
        Assert.False(CdmBackup.TryParse(path, out _, out _));
    }

    [Fact]
    public void Evaluate_Safe_WhenJunctionAndTargetAtLeastAsLarge()
    {
        var ev = CdmBackup.Evaluate(
            @"C:\Users\WK\AppData\Local\Kingsoft.cdm-backup-20261112100000",
            new DirectoryStats { TotalBytes = 1000, FileCount = 10 },
            @"D:\CDriveMigrator\C\Users\WK\AppData\Local\Kingsoft",
            targetExists: true,
            new DirectoryStats { TotalBytes = 1000, FileCount = 10 },
            Record(@"C:\Users\WK\AppData\Local\Kingsoft", @"D:\CDriveMigrator\C\Users\WK\AppData\Local\Kingsoft", @"C:\Users\WK\AppData\Local\Kingsoft.cdm-backup-20261112100000"));
        Assert.True(ev.IsSafeToDelete);
        Assert.True(ev.SizeLooksSafe);
        Assert.Empty(ev.Warnings);
        Assert.Contains("可安全删除", ev.StatusText);
    }

    [Fact]
    public void Evaluate_Warns_WhenNotJunction_OrTargetMissing_OrSmaller()
    {
        var noJunction = CdmBackup.Evaluate(@"C:\a\App.cdm-backup-20261112100000",
            new DirectoryStats { TotalBytes = 100, FileCount = 2 }, null, false, null, null);
        Assert.False(noJunction.IsSafeToDelete);
        Assert.Contains(noJunction.Warnings, w => w.Contains("不是目录联接"));
        Assert.Contains(noJunction.Warnings, w => w.Contains("唯一副本") || w.Contains("不存在"));

        var mismatch = CdmBackup.Evaluate(@"C:\a\App.cdm-backup-20261112100000",
            new DirectoryStats { TotalBytes = 100, FileCount = 2 },
            @"E:\wrong", true, new DirectoryStats { TotalBytes = 100, FileCount = 2 },
            Record(@"C:\a\App", @"D:\expected", @"C:\a\App.cdm-backup-20261112100000"));
        Assert.False(mismatch.IsSafeToDelete);
        Assert.Contains(mismatch.Warnings, w => w.Contains("与迁移记录不符"));

        var smaller = CdmBackup.Evaluate(@"C:\a\App.cdm-backup-20261112100000",
            new DirectoryStats { TotalBytes = 10_000, FileCount = 100 },
            @"D:\a\App", true, new DirectoryStats { TotalBytes = 100, FileCount = 2 },
            Record(@"C:\a\App", @"D:\a\App", @"C:\a\App.cdm-backup-20261112100000"));
        Assert.False(smaller.IsSafeToDelete);
        Assert.False(smaller.SizeLooksSafe);
        Assert.Contains(smaller.Warnings, w => w.Contains("明显小于备份"));
    }

    [Fact]
    public void FindRecord_PrefersBackupPath_ThenMigratedSource()
    {
        var backup = @"C:\a\App.cdm-backup-20261112100000";
        var recs = new[]
        {
            Record(@"C:\a\App", @"D:\old", @"C:\a\App.cdm-backup-20200101000000", RecordState.BackupDeleted),
            Record(@"C:\a\App", @"D:\new", backup),
        };
        var hit = CdmBackup.FindRecord(recs, backup, @"C:\a\App");
        Assert.NotNull(hit);
        Assert.Equal(@"D:\new", hit!.TargetPath);
    }

    [Fact]
    public void Apply_DeleteBackup_MatchesByBackupPath_WhenIdDiffers()
    {
        var id = Guid.NewGuid();
        var records = new List<MigrationRecord>
        {
            Record(@"C:\a\App", @"D:\a\App", @"C:\a\App.cdm-backup-20261112100000"),
        };
        records[0] = records[0] with { Id = id, State = RecordState.Migrated };
        var results = new[]
        {
            new ItemResult
            {
                ItemId = Guid.NewGuid(), // 残留备份扫描时可能没有原记录 Id
                Outcome = ItemOutcome.Succeeded,
                SourcePath = @"C:\a\App",
                TargetPath = @"D:\a\App",
                BackupPath = @"C:\a\App.cdm-backup-20261112100000",
            },
        };
        var updated = MigrationRecordStore.Apply(records, JobKind.DeleteBackup, results);
        Assert.Equal(RecordState.BackupDeleted, updated[0].State);
    }

    [Fact]
    public void DeleteBackup_ForceRequiredWhenUnsafe_AndClearsReadOnly()
    {
        const string src = @"C:\Users\alice\AppData\Local\App";
        const string dst = @"E:\CDriveMigrator\C\Users\alice\AppData\Local\App";
        const string backup = src + ".cdm-backup-20261112100000";
        var fs = new FakeMigrationOperations();
        fs.AddTree(src, ("a.dat", 100));
        var engine = new MigrationEngine(fs, NullJournalStore.Instance, null, null, () => new DateTime(2026, 11, 12, 10, 0, 0));
        var item = new MigrationItem
        {
            DisplayName = "App", SourcePath = src, TargetPath = dst, Risk = RiskLevel.Low, EstimatedBytes = 100, UserConfirmed = true,
        };
        var migrated = engine.ExecuteItem(item, new MigrationOptions { SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0 });
        Assert.Equal(ItemOutcome.Succeeded, migrated.Outcome);
        Assert.Equal(backup, migrated.BackupPath);

        // 破坏联接后，默认拒绝删除
        fs.Junctions.Remove(src);
        var denied = engine.DeleteBackup(new MigrationRecordRef(migrated.ItemId, "App", src, dst, backup));
        Assert.NotEqual(ItemOutcome.Succeeded, denied.Outcome);
        Assert.Contains("安全检查未通过", denied.Message);
        Assert.Contains(backup, fs.Dirs);

        // 用户确认后允许删除，并会先清只读
        var forced = engine.DeleteBackup(new MigrationRecordRef(migrated.ItemId, "App", src, dst, backup), force: true);
        Assert.Equal(ItemOutcome.Succeeded, forced.Outcome);
        Assert.DoesNotContain(backup, fs.Dirs);
        Assert.Contains("ClearReadOnlyAttributes", fs.Calls);
    }

    [Fact]
    public void EnumerateCandidates_SkipsBackupDirectories_AndListsThemSeparately()
    {
        var root = Path.Combine(Path.GetTempPath(), "cdm-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var local = Path.Combine(root, "Local");
            var roaming = Path.Combine(root, "Roaming");
            Directory.CreateDirectory(Path.Combine(local, "Google"));
            var backup = Path.Combine(local, "Google.cdm-backup-20261112100000");
            Directory.CreateDirectory(backup);
            File.WriteAllText(Path.Combine(backup, "x.dat"), "data");
            Directory.CreateDirectory(roaming);
            var roots = new KnownRoots
            {
                SystemDrive = root + Path.DirectorySeparatorChar,
                WindowsDir = Path.Combine(root, "Windows"),
                ProgramFiles = Path.Combine(root, "Program Files"),
                ProgramFilesX86 = Path.Combine(root, "Program Files (x86)"),
                ProgramData = Path.Combine(root, "ProgramData"),
                UsersRoot = Path.Combine(root, "Users"),
                UserProfile = Path.Combine(root, "Users", "me"),
                LocalAppData = local,
                RoamingAppData = roaming,
                TempDir = Path.Combine(root, "Temp"),
            };
            var scanner = new Scanner(roots, new RiskRuleEngine(roots));
            var opts = new ScanOptions
            {
                IncludeProgramFiles = false, IncludeProgramData = false, IncludeUserProfile = false,
                IncludeInstalledPrograms = false, IncludeAppData = true, MinBytes = 0,
            };
            var cands = scanner.EnumerateCandidates(opts);
            Assert.Contains(cands, c => Path.GetFileName(c.Path).Equals("Google", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(cands, c => CdmBackup.IsBackupDirectory(c.Path));
            var leftovers = scanner.CollectLeftoverBackups(opts, records: null,
                getJunction: _ => null, pathExists: _ => false);
            Assert.Contains(leftovers, b => WinPath.EqualsPath(b.BackupPath, backup) || b.BackupPath.Contains("Google.cdm-backup-"));
            Assert.False(leftovers[0].IsSafeToDelete);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static MigrationRecord Record(string src, string dst, string backup, RecordState state = RecordState.Migrated) => new()
    {
        Id = Guid.NewGuid(), DisplayName = "app", SourcePath = src, TargetPath = dst, BackupPath = backup, State = state,
    };
}
