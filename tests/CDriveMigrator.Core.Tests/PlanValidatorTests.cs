using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Risk;

namespace CDriveMigrator.Core.Tests;

internal sealed class FakePlanEnvironment : IPlanEnvironment
{
    public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Reparse { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> NonEmpty { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DriveFacts> Drives { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool DirectoryExists(string path) => Dirs.Contains(WinPath.Normalize(path));
    public bool FileExists(string path) => Files.Contains(WinPath.Normalize(path));
    public bool IsReparsePoint(string path) => Reparse.Contains(WinPath.Normalize(path));
    public bool IsDirectoryEmpty(string path) => !NonEmpty.Contains(WinPath.Normalize(path));
    public DriveFacts? GetDrive(string driveRoot) => Drives.TryGetValue(driveRoot, out var d) ? d : null;
}

public class PlanValidatorTests
{
    private static readonly KnownRoots Roots = KnownRoots.ForUser("alice");
    private const long GB = 1024L * 1024 * 1024;

    private static (PlanValidator, FakePlanEnvironment) Setup()
    {
        var env = new FakePlanEnvironment();
        env.Drives[@"C:\"] = new DriveFacts(@"C:\", true, DriveKind.Fixed, "NTFS", 5 * GB);
        env.Drives[@"D:\"] = new DriveFacts(@"D:\", true, DriveKind.Fixed, "NTFS", 100 * GB);
        env.Drives[@"E:\"] = new DriveFacts(@"E:\", true, DriveKind.Removable, "exFAT", 100 * GB);
        env.Drives[@"F:\"] = new DriveFacts(@"F:\", true, DriveKind.Fixed, "FAT32", 100 * GB);
        return (new PlanValidator(Roots, new RiskRuleEngine(Roots)), env);
    }

    private static MigrationItem Item(string src, string? dst = null, RiskLevel risk = RiskLevel.Low, long bytes = GB, bool confirmed = false) => new()
    {
        DisplayName = WinPath.GetName(src),
        SourcePath = src,
        TargetPath = dst ?? MigrationPlanner.BuildTargetPath(src, @"D:\CDM"),
        Risk = risk,
        EstimatedBytes = bytes,
        UserConfirmed = confirmed,
    };

    private static MigrationPlan Plan(ExecutionMode mode, params MigrationItem[] items) => new() { TargetRoot = @"D:\CDM", Items = items, Mode = mode };

    private static IEnumerable<string> Codes(PlanValidationResult r) => r.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Code);

    [Fact]
    public void ChromeWebsiteCache_RequiresConfirmationAndRejectsLinkedParent()
    {
        var (validator, env) = Setup();
        const string profile = @"C:\Users\alice\AppData\Local\Google\Chrome\User Data\Profile 2";
        const string cache = profile + @"\Service Worker\CacheStorage";
        env.Dirs.Add(cache);
        var confirmed = Item(cache, risk: RiskLevel.Medium, confirmed: true);
        Assert.True(validator.Validate(Plan(ExecutionMode.Individual, confirmed), env).IsValid);
        Assert.Contains("M-ONECLICK-LOW-ONLY", Codes(validator.Validate(Plan(ExecutionMode.OneClickLowRisk, confirmed), env)));
        env.Reparse.Add(profile);
        Assert.Contains("S-LINKED-PARENT", Codes(validator.Validate(Plan(ExecutionMode.Individual, confirmed), env)));
    }

    [Fact]
    public void ValidLowRiskItem_Passes()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Users\alice\.gradle");
        var r = v.Validate(Plan(ExecutionMode.OneClickLowRisk, Item(@"C:\Users\alice\.gradle")), env);
        Assert.True(r.IsValid, string.Join("；", r.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void OneClick_RejectsMediumAndHigh()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Users\alice\AppData\Local\SomeApp");
        var r = v.Validate(Plan(ExecutionMode.OneClickLowRisk, Item(@"C:\Users\alice\AppData\Local\SomeApp", risk: RiskLevel.Medium, confirmed: true)), env);
        Assert.Contains("M-ONECLICK-LOW-ONLY", Codes(r));
    }

    [Fact]
    public void Individual_RequiresConfirmation_ForMediumHigh()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Program Files\SomeApp");
        var unconfirmed = v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Program Files\SomeApp", risk: RiskLevel.High)), env);
        Assert.Contains("M-NEEDS-CONFIRM", Codes(unconfirmed));
        var confirmed = v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Program Files\SomeApp", risk: RiskLevel.High, confirmed: true)), env);
        Assert.True(confirmed.IsValid, string.Join("；", confirmed.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void RiskDowngrade_InPlanFile_IsRejected()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Program Files\SomeApp");
        // 计划文件声称低风险，但规则评估为高风险
        var r = v.Validate(Plan(ExecutionMode.OneClickLowRisk, Item(@"C:\Program Files\SomeApp", risk: RiskLevel.Low)), env);
        Assert.Contains("R-DOWNGRADED", Codes(r));
    }

    [Fact]
    public void DoNotMigrate_IsAlwaysRejected()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Windows\WinSxS");
        var r = v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Windows\WinSxS", @"D:\x", RiskLevel.Low, confirmed: true)), env);
        Assert.Contains("R-DO-NOT-MIGRATE", Codes(r));
    }

    [Fact]
    public void Target_Checks()
    {
        var (v, env) = Setup();
        var src = @"C:\Users\alice\.gradle";
        env.Dirs.Add(src);

        Assert.Contains("T-SAME-DRIVE", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"C:\Elsewhere\gradle")), env)));
        Assert.Contains("T-DRIVE-NOT-FIXED", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"E:\gradle")), env)));
        Assert.Contains("T-FILESYSTEM", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"F:\gradle")), env)));
        Assert.Contains("T-DRIVE-NOT-READY", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"Z:\gradle")), env)));
        Assert.Contains("T-NOT-QUALIFIED", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"\\nas\share\gradle")), env)));
        Assert.Contains("T-DRIVE-ROOT", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"D:\")), env)));

        env.Dirs.Add(@"D:\busy");
        env.NonEmpty.Add(@"D:\busy");
        Assert.Contains("T-NOT-EMPTY", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"D:\busy")), env)));

        env.Dirs.Add(@"D:\empty");
        Assert.True(v.Validate(Plan(ExecutionMode.Individual, Item(src, @"D:\empty")), env).IsValid);
    }

    [Fact]
    public void Source_Checks()
    {
        var (v, env) = Setup();
        Assert.Contains("S-NOT-FOUND", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Users\alice\.gradle")), env)));
        env.Dirs.Add(@"C:\Users\alice\.gradle");
        env.Reparse.Add(@"C:\Users\alice\.gradle");
        Assert.Contains("S-IS-REPARSE", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Users\alice\.gradle")), env)));
    }

    [Fact]
    public void Unsafe_Characters_Rejected()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Users\alice\.gradle");
        Assert.Contains("P-UNSAFE-CHARS", Codes(v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Users\alice\.gradle", @"D:\%TEMP%\x")), env)));
    }

    [Fact]
    public void Overlapping_Sources_And_Targets_Rejected()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Users\alice\.gradle");
        env.Dirs.Add(@"C:\Users\alice\.gradle\caches");
        env.Dirs.Add(@"C:\Users\alice\.m2");
        var r = v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Users\alice\.gradle"), Item(@"C:\Users\alice\.gradle\caches")), env);
        Assert.Contains("P-OVERLAP-SOURCE", Codes(r));
        var r2 = v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Users\alice\.gradle", @"D:\same"), Item(@"C:\Users\alice\.m2", @"D:\same\sub")), env);
        Assert.Contains("P-OVERLAP-TARGET", Codes(r2));
    }

    [Fact]
    public void Space_IsChecked_PerTargetDrive_WithMargin()
    {
        var (v, env) = Setup();
        env.Dirs.Add(@"C:\Users\alice\.gradle");
        // 95GB * 1.1 + 1GB > 100GB
        var r = v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Users\alice\.gradle", bytes: 95 * GB)), env);
        Assert.Contains("T-NO-SPACE", Codes(r));
        var ok = v.Validate(Plan(ExecutionMode.Individual, Item(@"C:\Users\alice\.gradle", bytes: 80 * GB)), env);
        Assert.DoesNotContain("T-NO-SPACE", Codes(ok));
    }

    [Fact]
    public void EmptyPlan_Invalid()
    {
        var (v, env) = Setup();
        Assert.False(v.Validate(Plan(ExecutionMode.Individual), env).IsValid);
    }

    [Fact]
    public void Planner_MirrorsSourceStructure()
    {
        Assert.Equal(@"D:\CDM\C\program files\Foo", MigrationPlanner.BuildTargetPath(@"c:\program files\Foo\", @"D:\CDM\"));
        Assert.Equal(@"D:\CDM\C\Users\alice\.gradle", MigrationPlanner.BuildTargetPath(@"C:\Users\alice\.gradle", @"D:\CDM"));
    }
}
