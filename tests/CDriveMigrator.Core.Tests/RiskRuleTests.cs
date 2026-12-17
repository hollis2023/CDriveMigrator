using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Risk;

namespace CDriveMigrator.Core.Tests;

public class RiskRuleTests
{
    private static readonly KnownRoots Roots = KnownRoots.ForUser("alice");
    private static RiskRuleEngine Engine(params ServiceImage[] services) => new(Roots, new StaticServiceCatalog(services));

    [Theory]
    [InlineData(@"Default\Cache", true)]
    [InlineData(@"Profile 2\Service Worker\CacheStorage", true)]
    [InlineData(@"Default\Network", false)]
    [InlineData(@"Profile backup\Service Worker\CacheStorage", false)]
    public void ChromeCacheRuleMatchesOnlyExpectedFolders(string path, bool classified)
    {
        var risk = Engine().Assess(WinPath.Combine(Roots.LocalAppData, @"Google\Chrome\User Data", path));
        Assert.Equal(classified, risk.RuleIds.Contains("R-CHROME-CACHE"));
    }

    [Theory]
    // 不迁：系统与关键根目录
    [InlineData(@"C:\", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Windows", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Windows\WinSxS", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Windows.old", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files\WindowsApps", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files\Common Files", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files\Windows Defender", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files\NVIDIA Corporation", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files (x86)\Kaspersky Lab", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files\Huorong", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files (x86)\360\360Safe", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files (x86)\EasyAntiCheat", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Program Files\Riot Vanguard", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\ProgramData\Microsoft", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\ProgramData\Package Cache", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\alice", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\alice\AppData\Local", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\alice\AppData\Local\Temp", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\alice\AppData\Local\Microsoft\Windows", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\alice\AppData\Local\Packages", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\alice\AppData\Roaming\Microsoft", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\alice\Documents", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\bob\AppData\Local\Foo", RiskLevel.DoNotMigrate)]
    [InlineData(@"C:\Users\Public\Documents", RiskLevel.DoNotMigrate)]
    [InlineData(@"D:\Games\Foo", RiskLevel.DoNotMigrate)]
    // 高
    [InlineData(@"C:\Program Files\SomeApp", RiskLevel.High)]
    [InlineData(@"C:\Program Files (x86)\Steam", RiskLevel.High)]
    [InlineData(@"C:\Program Files\Microsoft Office", RiskLevel.High)]
    [InlineData(@"C:\ProgramData\SomeVendor", RiskLevel.High)]
    [InlineData(@"C:\Games", RiskLevel.High)]
    // 中
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Microsoft VS Code", RiskLevel.Medium)]
    [InlineData(@"C:\Users\alice\AppData\Roaming\Code", RiskLevel.Medium)]
    [InlineData(@"C:\Users\alice\AppData\Local\SomeApp", RiskLevel.Medium)]
    [InlineData(@"C:\Users\alice\Documents\WeChat Files", RiskLevel.Medium)]
    [InlineData(@"C:\Users\alice\.docker", RiskLevel.Medium)]
    // 低：可重建缓存
    [InlineData(@"C:\Users\alice\.nuget\packages", RiskLevel.Low)]
    [InlineData(@"C:\Users\alice\.gradle", RiskLevel.Low)]
    [InlineData(@"C:\Users\alice\.m2", RiskLevel.Low)]
    [InlineData(@"C:\Users\alice\AppData\Local\npm-cache", RiskLevel.Low)]
    [InlineData(@"C:\Users\alice\AppData\Local\pip\Cache", RiskLevel.Low)]
    [InlineData(@"C:\Users\alice\AppData\Local\JetBrains", RiskLevel.Low)]
    [InlineData(@"C:\Users\alice\AppData\Local\SomeCache", RiskLevel.Low)]
    public void Location_Baseline(string path, RiskLevel expected)
    {
        var r = Engine().Assess(path);
        Assert.True(expected == r.Level, $"{path}: 期望 {expected}，实际 {r.Level}（{r.ReasonText}）");
        Assert.NotEmpty(r.Reasons);
    }

    [Fact]
    public void StoreApps_HaveOfficialHint()
    {
        var r = Engine().Assess(@"C:\Program Files\WindowsApps\Foo_1.0_x64__abc");
        Assert.Equal(RiskLevel.DoNotMigrate, r.Level);
        Assert.Equal(OfficialMoveKind.StoreAppMove, r.OfficialHint?.Kind);
        Assert.Equal("ms-settings:appsfeatures", r.OfficialHint?.LaunchUri);
    }

    [Fact]
    public void KnownFolder_HasLocationHint()
    {
        var r = Engine().Assess(@"C:\Users\alice\Downloads");
        Assert.Equal(OfficialMoveKind.KnownFolderLocation, r.OfficialHint?.Kind);
    }

    [Fact]
    public void Service_Escalates_ToDoNotMigrate()
    {
        var engine = Engine(new ServiceImage("FooSvc", "\"C:\\Program Files\\Foo\\bin\\foosvc.exe\" -k run", false));
        Assert.Equal(RiskLevel.DoNotMigrate, engine.Assess(@"C:\Program Files\Foo").Level);
        Assert.Contains("R-SERVICE", engine.Assess(@"C:\Program Files\Foo").RuleIds);
        Assert.Equal(RiskLevel.High, engine.Assess(@"C:\Program Files\Bar").Level);
    }

    [Fact]
    public void Driver_Service_With_SystemRoot_Path_DoesNotAffectOthers()
    {
        var engine = Engine(new ServiceImage("foodrv", @"\SystemRoot\System32\drivers\foo.sys", true));
        Assert.Equal(RiskLevel.High, engine.Assess(@"C:\Program Files\Foo").Level);
    }

    [Fact]
    public void Content_Escalations()
    {
        var e = Engine();
        Assert.Equal(RiskLevel.DoNotMigrate, e.Assess(@"C:\Users\alice\.gradle", new DirectoryStats { DriverFiles = 1 }).Level);
        Assert.Equal(RiskLevel.DoNotMigrate, e.Assess(@"C:\Users\alice\.gradle", new DirectoryStats { InnerReparsePoints = 2 }).Level);
        Assert.Equal(RiskLevel.DoNotMigrate, e.Assess(@"C:\Program Files (x86)\SomeGame", new DirectoryStats { Markers = new[] { "EasyAntiCheat" } }).Level);
        Assert.Equal(RiskLevel.DoNotMigrate, e.Assess(@"C:\Users\alice\.gradle", isReparsePoint: true).Level);
        Assert.Equal(RiskLevel.Medium, e.Assess(@"C:\Users\alice\.gradle", new DirectoryStats { InaccessibleEntries = 3 }).Level);
        // 低风险缓存中有 exe 不升级
        Assert.Equal(RiskLevel.Low, e.Assess(@"C:\Users\alice\.nuget\packages", new DirectoryStats { ExecutableFiles = 50 }).Level);
    }

    [Fact]
    public void Program_Flags_Escalate()
    {
        var e = Engine();
        var sys = new InstalledProgramInfo { DisplayName = "X", IsSystemComponent = true };
        Assert.Equal(RiskLevel.DoNotMigrate, e.Assess(@"C:\Program Files\X", program: sys).Level);
        var msi = new InstalledProgramInfo { DisplayName = "Y", IsWindowsInstaller = true };
        Assert.Contains("R-MSI", e.Assess(@"C:\Users\alice\AppData\Local\Programs\Y", program: msi).RuleIds);
        Assert.Equal(RiskLevel.High, e.Assess(@"C:\Users\alice\AppData\Local\Programs\Y", program: msi).Level);
        var av = new InstalledProgramInfo { DisplayName = "Z", Publisher = "Bitdefender" };
        Assert.Equal(RiskLevel.DoNotMigrate, e.Assess(@"C:\Program Files\Z", program: av).Level);
    }

    [Fact]
    public void Keyword_Matching_AvoidsObviousFalsePositives()
    {
        var e = Engine();
        // "360Chrome" 不等于 "360"/"360Safe"；"AVGames" 不等于 "AVG"
        Assert.Equal(RiskLevel.High, e.Assess(@"C:\Program Files\AVGames").Level);
        Assert.Equal(RiskLevel.High, e.Assess(@"C:\Program Files (x86)\JetBrains").Level);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"relative\path")]
    [InlineData(@"\\server\share\x")]
    public void InvalidPaths_AreDoNotMigrate(string? p) => Assert.Equal(RiskLevel.DoNotMigrate, Engine().Assess(p!).Level);
}

public class ServiceImagePathParserTests
{
    [Theory]
    [InlineData("\"C:\\Program Files\\Foo\\svc.exe\" -run", @"C:\Program Files\Foo\svc.exe")]
    [InlineData(@"C:\Program Files\Foo\svc.exe -run", @"C:\Program Files\Foo\svc.exe")]
    [InlineData(@"\SystemRoot\System32\drivers\x.sys", @"C:\Windows\System32\drivers\x.sys")]
    [InlineData(@"System32\drivers\x.sys", @"C:\Windows\System32\drivers\x.sys")]
    [InlineData(@"\??\C:\Program Files\AV\drv.sys", @"C:\Program Files\AV\drv.sys")]
    [InlineData(@"%SystemRoot%\system32\svchost.exe -k netsvcs", @"C:\Windows\system32\svchost.exe")]
    public void Extract(string image, string expected) =>
        Assert.Equal(expected, ServiceImagePathParser.ExtractExecutable(image, @"C:\Windows"), ignoreCase: true);
}
