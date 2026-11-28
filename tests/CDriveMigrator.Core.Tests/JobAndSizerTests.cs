using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Tests;

public sealed class JobFilesTests : IDisposable
{
    private readonly string _jobsRoot = Path.Combine(Path.GetTempPath(), "cdm-jobs-" + Guid.NewGuid().ToString("N"), "jobs");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_jobsRoot)!, true); } catch { }
    }

    private static HelperJob NewJob(bool confirmed = true) => new()
    {
        Kind = JobKind.Migrate,
        Roots = KnownRoots.ForUser("alice"),
        ConfirmedByUser = confirmed,
        Plan = new MigrationPlan
        {
            TargetRoot = @"D:\CDM",
            Items = new[] { new MigrationItem { DisplayName = "g", SourcePath = @"C:\Users\alice\.gradle", TargetPath = @"D:\CDM\C\Users\alice\.gradle", Risk = RiskLevel.Low } },
            Mode = ExecutionMode.OneClickLowRisk,
        },
    };

    [Fact]
    public void RoundTrip_WithHash()
    {
        var job = NewJob();
        var (path, hash) = JobFiles.WriteJob(_jobsRoot, job);
        var read = JobFiles.ReadAndVerify(path, hash);
        Assert.Equal(job.JobId, read.JobId);
        Assert.Equal(ExecutionMode.OneClickLowRisk, read.Plan!.Mode);
        Assert.Equal(@"C:\Users\alice\.gradle", read.Plan.Items[0].SourcePath);
        Assert.Contains("\"OneClickLowRisk\"", File.ReadAllText(path)); // 枚举以字符串保存，便于审计
    }

    [Fact]
    public void TamperedJob_IsRejected()
    {
        var (path, hash) = JobFiles.WriteJob(_jobsRoot, NewJob());
        File.WriteAllText(path, File.ReadAllText(path).Replace(".gradle", "..\\..\\Windows"));
        Assert.Throws<InvalidDataException>(() => JobFiles.ReadAndVerify(path, hash));
    }

    [Fact]
    public void UnconfirmedJob_IsRejected()
    {
        var (path, hash) = JobFiles.WriteJob(_jobsRoot, NewJob(confirmed: false));
        Assert.Throws<InvalidDataException>(() => JobFiles.ReadAndVerify(path, hash));
    }

    [Fact]
    public void JobOutsideJobsDir_IsRejected()
    {
        var dir = Path.Combine(Path.GetDirectoryName(_jobsRoot)!, "elsewhere");
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, "job.json");
        File.WriteAllText(p, "{}");
        Assert.Throws<InvalidDataException>(() => JobFiles.ReadAndVerify(p, JobFiles.Sha256Hex(File.ReadAllBytes(p))));
    }

    [Fact]
    public void Roots_MustMatchHelperEnvironment()
    {
        var helper = KnownRoots.ForUser("admin");
        JobFiles.ValidateRoots(KnownRoots.ForUser("alice"), helper); // 不同用户允许（UAC 可能用另一个管理员账户）
        var forged = KnownRoots.ForUser("alice") with { WindowsDir = @"C:\NotWindows" };
        Assert.Throws<InvalidDataException>(() => JobFiles.ValidateRoots(forged, helper));
        var outside = KnownRoots.ForUser("alice") with { UserProfile = @"C:\Windows\System32" };
        Assert.Throws<InvalidDataException>(() => JobFiles.ValidateRoots(outside, helper));
    }

    [Fact]
    public void Records_Apply_Results()
    {
        var id = Guid.NewGuid();
        var migrated = MigrationRecordStore.Apply(new(), JobKind.Migrate, new[]
        {
            new ItemResult { ItemId = id, DisplayName = "g", SourcePath = "C:\\a", TargetPath = "D:\\a", BackupPath = "C:\\a.cdm-backup-1", Outcome = ItemOutcome.Succeeded, BytesMoved = 5 },
            new ItemResult { ItemId = Guid.NewGuid(), DisplayName = "fail", Outcome = ItemOutcome.RolledBack },
        });
        Assert.Single(migrated);
        Assert.Equal(RecordState.Migrated, migrated[0].State);
        var deleted = MigrationRecordStore.Apply(migrated, JobKind.DeleteBackup, new[] { new ItemResult { ItemId = id, Outcome = ItemOutcome.Succeeded } });
        Assert.Equal(RecordState.BackupDeleted, deleted[0].State);
        Assert.Null(deleted[0].ToRef().BackupPath);
    }
}

public sealed class DirectorySizerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cdm-size-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Measures_Files_And_Features()
    {
        Directory.CreateDirectory(Path.Combine(_root, "a", "EasyAntiCheat"));
        File.WriteAllBytes(Path.Combine(_root, "a", "x.bin"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(_root, "game.exe"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_root, "drv.sys"), new byte[5]);
        var outside = Path.Combine(_root + "-outside");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "big.bin"), new byte[100_000]);
        bool linked = true;
        try { Directory.CreateSymbolicLink(Path.Combine(_root, "link"), outside); } catch { linked = false; }

        var s = DirectorySizer.Measure(_root);
        Assert.Equal(1015, s.TotalBytes); // 不跟随链接
        Assert.Equal(3, s.FileCount);
        Assert.Equal(1, s.DriverFiles);
        Assert.Equal(1, s.ExecutableFiles);
        Assert.Contains("EasyAntiCheat", s.Markers);
        if (linked) Assert.Equal(1, s.InnerReparsePoints);
        Directory.Delete(outside, true);
    }

    [Fact]
    public void SizeFormatter_Formats()
    {
        Assert.Equal("512 B", SizeFormatter.Format(512));
        Assert.Equal("1.5 KB", SizeFormatter.Format(1536));
        Assert.Equal("2 GB", SizeFormatter.Format(2L * 1024 * 1024 * 1024));
    }
}
