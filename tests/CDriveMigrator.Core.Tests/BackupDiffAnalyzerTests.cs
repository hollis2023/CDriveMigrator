using CDriveMigrator.Core.Migration;

namespace CDriveMigrator.Core.Tests;

public class BackupDiffAnalyzerTests
{
    private const string B = @"C:\Users\WK\AppData\Local\Kingsoft.cdm-backup-20261112131144";
    private const string T = @"D:\CDriveMigrator\C\Users\WK\AppData\Local\Kingsoft";

    [Theory]
    [InlineData("update", true)]
    [InlineData("Updates", true)]
    [InlineData("cache", true)]
    [InlineData("Caches", true)]
    [InlineData("GPUCache", true)]
    [InlineData("Code Cache", true)]
    [InlineData("temp", true)]
    [InlineData("TMP", true)]
    [InlineData("download", true)]
    [InlineData("Downloads", true)]
    [InlineData("log", true)]
    [InlineData("logs", true)]
    [InlineData("crashpad", true)]
    [InlineData("CrashDumps", true)]
    [InlineData("crash_reports", true)]
    [InlineData("installer", true)]
    [InlineData("package", true)]
    [InlineData("packages", true)]
    [InlineData("WPS Office", false)]
    [InlineData("office6", false)]
    [InlineData("addons", false)]
    [InlineData("templates", false)]
    [InlineData("userdata", false)]
    [InlineData("", false)]
    public void IsCacheLikeName(string name, bool expected) => Assert.Equal(expected, BackupDiffAnalyzer.IsCacheLikeName(name));

    [Theory]
    [InlineData("12.1.0.29161", true)]
    [InlineData("1.2", true)]
    [InlineData("v2.0.1", true)]
    [InlineData("office6", false)]
    [InlineData("2026", false)]
    [InlineData("1.x", false)]
    public void IsVersionLikeName(string name, bool expected) => Assert.Equal(expected, BackupDiffAnalyzer.IsVersionLikeName(name));

    [Fact]
    public void KingsoftLike_OldVersionAndCaches_AreSafe_SortedByDifference()
    {
        var fs = new MemoryTreeFs()
            .Add(B,
                (@"WPS Office\12.1.0.29161\office6\wps.exe", 900_000),
                (@"WPS Office\12.1.0.29161\office6\addons\kdesktopshellext\kdesktopshellext64.dll", 100_000),
                (@"WPS Office\12.1.0.30000\office6\wps.exe", 950_000),
                (@"wps\update\pkg1.7z", 400_000),
                (@"wps\cache\c1", 50_000),
                (@"office6\settings.ini", 10),
                (@"root.log", 5))
            .Add(T,
                (@"WPS Office\12.1.0.30000\office6\wps.exe", 950_000),
                (@"wps\cache\c2", 1_000),
                (@"office6\settings.ini", 12));

        var r = new BackupDiffAnalyzer(fs).Analyze(B, T);

        Assert.False(r.Partial);
        Assert.Equal(6 + 1, r.BackupFiles);
        Assert.Equal(1_000_000 + 400_000 + 50_000 + 5, r.OnlyInBackupBytes);
        Assert.Equal(r.OnlyInBackupBytes, r.OnlyInBackupSafeBytes);
        Assert.True(r.LooksSafe);
        Assert.Contains("可以安全删除", r.Verdict);
        Assert.Equal(1, r.ChangedFiles); // settings.ini 大小不同

        // 按"仅在备份"降序：WPS Office (1,000,000) > wps (450,000) > root files (5) > office6 (0)
        Assert.Equal(new[] { "WPS Office", "wps", BackupDiffAnalyzer.RootFilesName, "office6" }, r.Rows.Select(x => x.Name).ToArray());
        var wpsOffice = r.Rows[0];
        Assert.Equal(DiffCategory.OldVersion, wpsOffice.Children[0].Category);
        Assert.Equal("12.1.0.29161", wpsOffice.Children[0].Name);
        Assert.False(wpsOffice.Children[0].ExistsInTarget);
        Assert.Equal(DiffCategory.CacheOrUpdate, wpsOffice.Category); // 多出的全部在旧版本目录里
        var wps = r.Rows[1];
        Assert.Equal("update", wps.Children[0].Name);
        Assert.Equal(DiffCategory.CacheOrUpdate, wps.Children[0].Category);
        Assert.Equal(DiffCategory.NoDifference, r.Rows.Single(x => x.Name == "office6").Category);

        var text = r.Format();
        Assert.Contains("12.1.0.29161", text);
        Assert.Contains("缓存/更新，可安全删除", text);
        Assert.Contains(B, text);
        Assert.Contains(T, text);
    }

    [Fact]
    public void UnknownFolders_NeedConfirm()
    {
        var fs = new MemoryTreeFs()
            .Add(B, (@"userdata\docs\a.docx", 3_000), (@"cache\x", 1_000))
            .Add(T, (@"other.txt", 1));
        var r = new BackupDiffAnalyzer(fs).Analyze(B, T);
        Assert.False(r.LooksSafe);
        Assert.Equal(3_000, r.OnlyInBackupNeedsConfirmBytes);
        Assert.Equal("userdata", r.Rows[0].Name);
        Assert.Equal(DiffCategory.NeedsConfirm, r.Rows[0].Category);
        Assert.Equal(DiffCategory.NeedsConfirm, r.Rows[0].Children[0].Category);
        Assert.Equal(DiffCategory.CacheOrUpdate, r.Rows[1].Category);
        Assert.Contains("需确认", r.Verdict);
    }

    [Fact]
    public void VersionFolder_WithoutNewerVersionInTarget_NeedsConfirm()
    {
        var fs = new MemoryTreeFs()
            .Add(B, (@"App\1.0.0\a.dll", 10))
            .Add(T, (@"App\readme.txt", 1));
        var r = new BackupDiffAnalyzer(fs).Analyze(B, T);
        Assert.Equal(DiffCategory.NeedsConfirm, r.Rows[0].Children[0].Category);
        Assert.False(r.LooksSafe);
    }

    [Fact]
    public void SkipsReparsePoints_AndCountsUnreadable()
    {
        var fs = new MemoryTreeFs()
            .Add(B, (@"link\big.bin", 999_999), (@"locked\x", 5), (@"a.txt", 1))
            .Add(T, (@"a.txt", 1));
        fs.Reparse.Add(B + @"\link");
        fs.Unreadable.Add(B + @"\locked");
        var r = new BackupDiffAnalyzer(fs).Analyze(B, T);
        Assert.Equal(1, r.SkippedReparsePoints);
        Assert.Equal(1, r.UnreadableDirectories);
        Assert.Equal(0, r.OnlyInBackupBytes);
        Assert.DoesNotContain(r.Rows, x => x.Name == "link" && x.BackupBytes > 0);
    }

    [Fact]
    public void TargetMissing_IsNeverSafe()
    {
        var fs = new MemoryTreeFs().Add(B, (@"cache\a", 1));
        var r = new BackupDiffAnalyzer(fs).Analyze(B, T);
        Assert.True(r.TargetMissing);
        Assert.False(r.LooksSafe);
        Assert.Contains("唯一副本", r.Verdict);
    }

    [Fact]
    public void TimeBudget_ReportsPartial()
    {
        var fs = new MemoryTreeFs().Add(B, (@"a\1", 1), (@"b\2", 2), (@"c\3", 3)).Add(T, (@"x", 1));
        var now = TimeSpan.Zero;
        fs.OnEnumerate = () => now += TimeSpan.FromSeconds(30);
        var r = new BackupDiffAnalyzer(fs, () => now).Analyze(B, T, new BackupDiffOptions { TimeBudget = TimeSpan.FromSeconds(60) });
        Assert.True(r.Partial);
        Assert.Contains("时间上限", r.PartialReason);
        Assert.False(r.LooksSafe);
        Assert.Contains("对比未完成", r.Verdict);
    }

    [Fact]
    public void Cancellation_ReportsPartial()
    {
        using var cts = new CancellationTokenSource();
        var fs = new MemoryTreeFs().Add(B, (@"a\1", 1), (@"b\2", 2)).Add(T, (@"x", 1));
        fs.OnEnumerate = () => cts.Cancel();
        var r = new BackupDiffAnalyzer(fs).Analyze(B, T, null, cts.Token);
        Assert.True(r.Partial);
        Assert.Equal("已取消", r.PartialReason);
    }

    [Fact]
    public void EntryCap_ReportsPartial()
    {
        var files = Enumerable.Range(0, 50).Select(i => ($@"d{i}\f", 1L)).ToArray();
        var fs = new MemoryTreeFs().Add(B, files).Add(T, (@"x", 1));
        var r = new BackupDiffAnalyzer(fs).Analyze(B, T, new BackupDiffOptions { MaxEntries = 10 });
        Assert.True(r.Partial);
        Assert.Contains("条目上限", r.PartialReason);
    }

    [Fact]
    public void Identical_NoDifference()
    {
        var fs = new MemoryTreeFs().Add(B, (@"a\b\c", 10)).Add(T, (@"a\b\c", 10));
        var r = new BackupDiffAnalyzer(fs).Analyze(B, T);
        Assert.True(r.LooksSafe);
        Assert.Equal(0, r.OnlyInBackupBytes);
        Assert.Equal(DiffCategory.NoDifference, r.Rows[0].Category);
        Assert.Contains("没有目标里缺少的文件", r.Verdict);
    }
}
