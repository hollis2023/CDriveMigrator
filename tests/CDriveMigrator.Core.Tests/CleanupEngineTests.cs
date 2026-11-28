using CDriveMigrator.Core.Cleanup;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Tests;

/// <summary>在真实临时目录中测试清理引擎（跨平台）。</summary>
public sealed class CleanupEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cdm-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _temp;
    private readonly string _outside;

    public CleanupEngineTests()
    {
        _temp = Path.Combine(_root, "Local", "Temp");
        _outside = Path.Combine(_root, "Outside");
        Directory.CreateDirectory(_temp);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string MakeFile(string dir, string name, int bytes, TimeSpan age)
    {
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, name);
        File.WriteAllBytes(p, new byte[bytes]);
        File.SetLastWriteTimeUtc(p, DateTime.UtcNow - age);
        return p;
    }

    private CleanupCategory Cat(string root, double minAge = 24, string pattern = "*", params string[] blocking) => new()
    {
        Id = "t", Name = "测试", Description = "",
        Targets = new[] { new CleanupTarget { RootPattern = root, MinAgeHours = minAge, FilePattern = pattern } },
        BlockingProcesses = blocking,
    };

    [Fact]
    public void DeletesOnlyOldFiles_KeepsRoot_RemovesEmptySubdirs()
    {
        var old1 = MakeFile(_temp, "old.tmp", 1000, TimeSpan.FromDays(3));
        var old2 = MakeFile(Path.Combine(_temp, "sub", "deeper"), "old2.tmp", 500, TimeSpan.FromDays(3));
        var fresh = MakeFile(_temp, "fresh.tmp", 100, TimeSpan.FromMinutes(5));

        var engine = new CleanupEngine(new[] { Path.Combine(_root, "Local"), _temp });
        var preview = engine.Run(new[] { Cat(_temp) }, dryRun: true);
        Assert.Equal(1500, preview.TotalBytes);
        Assert.True(File.Exists(old1)); // 预览不删除

        var r = engine.Run(new[] { Cat(_temp) }, dryRun: false);
        Assert.Equal(1500, r.TotalBytes);
        Assert.Equal(2, r.TotalFiles);
        Assert.False(File.Exists(old1));
        Assert.False(File.Exists(old2));
        Assert.True(File.Exists(fresh));
        Assert.True(Directory.Exists(_temp));
        Assert.False(Directory.Exists(Path.Combine(_temp, "sub")));
    }

    [Fact]
    public void RefusesRootsOutsideAllowList()
    {
        var f = MakeFile(_outside, "keep.txt", 10, TimeSpan.FromDays(30));
        var engine = new CleanupEngine(new[] { _temp });
        var r = engine.Run(new[] { Cat(_outside, 0) }, dryRun: false);
        Assert.Equal(0, r.TotalFiles);
        Assert.True(File.Exists(f));
        Assert.False(engine.IsSafeRoot(_outside, out _));
        Assert.False(engine.IsSafeRoot(Path.Combine(_temp, "..", "..", "Outside"), out _));
    }

    [Fact]
    public void RefusesNonTempAllowListRootItself()
    {
        var local = Path.Combine(_root, "Local");
        var engine = new CleanupEngine(new[] { local, _temp });
        Assert.False(engine.IsSafeRoot(local, out var why));
        Assert.Contains("根目录", why);
        Assert.True(engine.IsSafeRoot(_temp, out _));
        Directory.CreateDirectory(Path.Combine(local, "D3DSCache"));
        Assert.True(engine.IsSafeRoot(Path.Combine(local, "D3DSCache"), out _));
    }

    [Fact]
    public void DoesNotFollowSymlinks()
    {
        var precious = MakeFile(_outside, "precious.dat", 42, TimeSpan.FromDays(30));
        var link = Path.Combine(_temp, "link-to-outside");
        try { Directory.CreateSymbolicLink(link, _outside); }
        catch (Exception) { return; } // 平台不支持则跳过
        var engine = new CleanupEngine(new[] { _temp });
        engine.Run(new[] { Cat(_temp, 0) }, dryRun: false);
        Assert.True(File.Exists(precious));
        Assert.True(Directory.Exists(_outside));
    }

    [Fact]
    public void RefusesRootThatIsSymlink()
    {
        var local = Path.Combine(_root, "Local");
        var linkedCache = Path.Combine(local, "FakeCache");
        MakeFile(_outside, "precious.dat", 42, TimeSpan.FromDays(30));
        try { Directory.CreateSymbolicLink(linkedCache, _outside); }
        catch (Exception) { return; }
        var engine = new CleanupEngine(new[] { local });
        var r = engine.Run(new[] { Cat(linkedCache, 0) }, dryRun: false);
        Assert.Equal(0, r.TotalFiles);
        Assert.True(File.Exists(Path.Combine(_outside, "precious.dat")));
    }

    [Fact]
    public void FilePattern_IsRespected()
    {
        var dir = Path.Combine(_root, "Local", "Explorer");
        var thumb = MakeFile(dir, "thumbcache_256.db", 10, TimeSpan.FromDays(1));
        var other = MakeFile(dir, "other.db", 10, TimeSpan.FromDays(1));
        var engine = new CleanupEngine(new[] { Path.Combine(_root, "Local") });
        engine.Run(new[] { Cat(dir, 0, "thumbcache_*.db") }, dryRun: false);
        Assert.False(File.Exists(thumb));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void BlockingProcess_SkipsCategory()
    {
        var f = MakeFile(_temp, "old.tmp", 10, TimeSpan.FromDays(3));
        var engine = new CleanupEngine(new[] { _temp }, new AlwaysRunning());
        var r = engine.Run(new[] { Cat(_temp, 0, "*", "msedge") }, dryRun: false);
        Assert.True(r.Categories[0].Blocked);
        Assert.True(File.Exists(f));
    }

    [Fact]
    public void WildcardRoots_Expand()
    {
        var userData = Path.Combine(_root, "Local", "Edge", "User Data");
        MakeFile(Path.Combine(userData, "Default", "Cache"), "a", 10, TimeSpan.FromDays(1));
        MakeFile(Path.Combine(userData, "Profile 1", "Cache"), "b", 20, TimeSpan.FromDays(1));
        Directory.CreateDirectory(Path.Combine(userData, "NoCache"));
        var roots = CleanupEngine.ExpandRoots(Path.Combine(userData, "*", "Cache")).ToList();
        Assert.Equal(2, roots.Count);
    }

    [Fact]
    public void Catalog_DoesNotOfferDangerousCleanups_AndDefaultsAreConservative()
    {
        var cats = CleanupCatalog.Build(KnownRoots.ForUser("alice"));
        var all = string.Join("|", cats.SelectMany(c => c.Targets).Select(t => t.RootPattern));
        Assert.DoesNotContain("WinSxS", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Windows.old", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SoftwareDistribution", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\Installer", all, StringComparison.OrdinalIgnoreCase);
        // 浏览器缓存与管理员类别默认不勾选
        Assert.All(cats.Where(c => c.Id.Contains("cache") && c.BlockingProcesses.Count > 0), c => Assert.False(c.DefaultSelected));
        Assert.All(cats.Where(c => c.RequiresAdmin), c => Assert.False(c.DefaultSelected));
        Assert.Contains(NotOfferedCleanups.Items, i => i.Name.Contains("ResetBase"));
    }

    private sealed class AlwaysRunning : IProcessProbe
    {
        public bool IsRunning(string processName) => true;
    }
}
