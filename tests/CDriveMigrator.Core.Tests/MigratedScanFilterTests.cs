using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Tests;

public class MigratedScanFilterTests
{
    private static ScanItem Item(string path, bool reparse, string name = "x") => new()
    {
        Name = name,
        Path = path,
        Kind = ScanItemKind.AppDataLocalFolder,
        IsReparsePoint = reparse,
        Risk = new RiskAssessment { Level = RiskLevel.Low },
    };

    private static MigrationRecord Rec(string path, RecordState state = RecordState.Migrated) => new()
    {
        Id = Guid.NewGuid(),
        DisplayName = "x",
        SourcePath = path,
        TargetPath = @"E:\CDM\" + path.TrimStart('C', ':').TrimStart('\\'),
        State = state,
    };

    [Fact]
    public void Migrated_AndStillJunction_IsHidden()
    {
        var path = @"C:\Users\hollis\AppData\Local\Doubao";
        var items = new[] { Item(path, reparse: true), Item(@"C:\Users\hollis\AppData\Local\Other", reparse: false) };
        var records = new[] { Rec(path) };

        var filtered = MigratedScanFilter.Apply(items, records);

        Assert.Single(filtered);
        Assert.Equal(@"C:\Users\hollis\AppData\Local\Other", filtered[0].Path, ignoreCase: true);
    }

    [Fact]
    public void BackupDeleted_AndStillJunction_IsHidden()
    {
        var path = @"C:\Users\hollis\AppData\Roaming\kingsoft";
        var filtered = MigratedScanFilter.Apply(
            new[] { Item(path, reparse: true) },
            new[] { Rec(path, RecordState.BackupDeleted) });
        Assert.Empty(filtered);
    }

    [Fact]
    public void Migrated_ButNoLongerJunction_IsKeptWithNote()
    {
        var path = @"C:\Users\hollis\AppData\Local\Doubao";
        var filtered = MigratedScanFilter.Apply(
            new[] { Item(path, reparse: false) },
            new[] { Rec(path) });

        Assert.Single(filtered);
        Assert.Equal(MigratedScanFilter.RebuiltNote, filtered[0].PriorMigrationNote);
        Assert.False(filtered[0].IsReparsePoint);
    }

    [Fact]
    public void NoRecord_NotFilteredEvenIfJunction()
    {
        // 手工 mklink：没有本工具记录 → 不过滤（风险规则会标不迁，由 UI「显示不迁」控制）
        var path = @"C:\Users\hollis\AppData\Local\HandMade";
        var filtered = MigratedScanFilter.Apply(
            new[] { Item(path, reparse: true) },
            Array.Empty<MigrationRecord>());
        Assert.Single(filtered);
        Assert.Null(filtered[0].PriorMigrationNote);
    }

    [Fact]
    public void Restored_Record_DoesNotHide()
    {
        var path = @"C:\Users\hollis\AppData\Local\Doubao";
        var filtered = MigratedScanFilter.Apply(
            new[] { Item(path, reparse: false) },
            new[] { Rec(path, RecordState.Restored) });
        Assert.Single(filtered);
        Assert.Null(filtered[0].PriorMigrationNote);
    }

    [Fact]
    public void PathNormalization_CaseAndTrailingSlash_Match()
    {
        var items = new[] { Item(@"C:\Users\Hollis\AppData\Local\Doubao\", reparse: true) };
        var records = new[] { Rec(@"c:\users\hollis\appdata\local\doubao") };
        Assert.Empty(MigratedScanFilter.Apply(items, records));
    }

    [Fact]
    public void MixedBatch_HidesOnlyIntactMigrations()
    {
        var a = @"C:\Users\a\AppData\Local\A";
        var b = @"C:\Users\a\AppData\Local\B";
        var c = @"C:\Users\a\AppData\Local\C";
        var items = new[]
        {
            Item(a, reparse: true, name: "A"),   // migrated + junction → hide
            Item(b, reparse: false, name: "B"),  // migrated + rebuilt → keep+note
            Item(c, reparse: false, name: "C"),  // no record → keep
        };
        var records = new[] { Rec(a), Rec(b, RecordState.BackupDeleted) };

        var filtered = MigratedScanFilter.Apply(items, records).ToList();
        Assert.Equal(2, filtered.Count);
        Assert.Contains(filtered, i => i.Name == "B" && i.PriorMigrationNote == MigratedScanFilter.RebuiltNote);
        Assert.Contains(filtered, i => i.Name == "C" && i.PriorMigrationNote == null);
        Assert.DoesNotContain(filtered, i => i.Name == "A");
    }
}
