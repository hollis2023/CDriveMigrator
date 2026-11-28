using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Tests;

public class PathCopyTests
{
    private static PathCopyPair Item(string? source, string? target = null) => new(source, target);

    [Fact]
    public void FormatSources_Single() =>
        Assert.Equal(@"C:\Users\me\App", PathCopyFormatter.FormatSources(new[] { Item(@"C:\Users\me\App") }));

    [Fact]
    public void FormatSources_Multiple_OneLinePerRow() =>
        Assert.Equal(
            @"C:\a" + Environment.NewLine + @"C:\b",
            PathCopyFormatter.FormatSources(new[] { Item(@"C:\a", @"D:\a"), Item(@"C:\b", @"D:\b") }));

    [Fact]
    public void FormatSources_SkipsEmpty() =>
        Assert.Equal(
            @"C:\keep",
            PathCopyFormatter.FormatSources(new[] { Item("  "), Item(@"C:\keep"), Item(null, @"D:\only-target") }));

    [Fact]
    public void FormatTargets_SingleAndMultiple()
    {
        Assert.Equal(@"D:\CDriveMigrator\App", PathCopyFormatter.FormatTargets(new[] { Item(@"C:\App", @"D:\CDriveMigrator\App") }));
        Assert.Equal(
            @"D:\a" + Environment.NewLine + @"D:\b",
            PathCopyFormatter.FormatTargets(new[] { Item(@"C:\a", @"D:\a"), Item(@"C:\b", @"D:\b") }));
    }

    [Fact]
    public void FormatTargets_MissingTarget_IsSkipped() =>
        Assert.Equal(
            @"D:\kept",
            PathCopyFormatter.FormatTargets(new[] { Item(@"C:\a"), Item(@"C:\b", @"D:\kept"), Item(@"C:\c", "  ") }));

    [Fact]
    public void FormatSourceAndTarget_WithTarget_UsesArrow() =>
        Assert.Equal(
            @"C:\App -> D:\CDriveMigrator\App",
            PathCopyFormatter.FormatSourceAndTarget(new[] { Item(@"C:\App", @"D:\CDriveMigrator\App") }));

    [Fact]
    public void FormatSourceAndTarget_MissingTarget_SourceOnly() =>
        Assert.Equal(@"C:\App", PathCopyFormatter.FormatSourceAndTarget(new[] { Item(@"C:\App") }));

    [Fact]
    public void FormatSourceAndTarget_Multiple_OneLinePerRow() =>
        Assert.Equal(
            @"C:\a -> D:\a" + Environment.NewLine + @"C:\b",
            PathCopyFormatter.FormatSourceAndTarget(new[] { Item(@"C:\a", @"D:\a"), Item(@"C:\b") }));

    [Fact]
    public void FormatStandard_NoTarget_SourceOnly() =>
        Assert.Equal(@"C:\App", PathCopyFormatter.FormatStandard(new[] { Item(@"C:\App") }));

    [Fact]
    public void FormatStandard_WithTarget_TabSeparated() =>
        Assert.Equal(
            "C:\\App\tD:\\CDriveMigrator\\App",
            PathCopyFormatter.FormatStandard(new[] { Item(@"C:\App", @"D:\CDriveMigrator\App") }));

    [Fact]
    public void FormatStandard_MixedMultiple_OneLinePerRow() =>
        Assert.Equal(
            "C:\\a\tD:\\a" + Environment.NewLine + @"C:\b",
            PathCopyFormatter.FormatStandard(new[] { Item(@"C:\a", @"D:\a"), Item(@"C:\b") }));

    [Fact]
    public void Coerce_AcceptsSingleItem_AndEnumerable()
    {
        var one = Item(@"C:\a");
        Assert.Equal(new[] { one }, PathCopyActions.Coerce(one));
        Assert.Equal(2, PathCopyActions.Coerce(new[] { Item(@"C:\a"), Item(@"C:\b") }).Count);
        Assert.Empty(PathCopyActions.Coerce(null));
        Assert.Empty(PathCopyActions.Coerce("not-a-path-item"));
        Assert.Single(PathCopyActions.Coerce((System.Collections.IEnumerable)new object[] { Item(@"C:\a"), "skip" }));
    }

    [Fact]
    public void CanCopySource_EnabledWhenAnySource_DisabledWhenEmpty()
    {
        var f = new Fixture();
        Assert.True(f.Actions.CanCopySource(new[] { Item(@"C:\a") }));
        Assert.True(f.Actions.CanCopySource(new[] { Item(null), Item(@"C:\a") }));
        Assert.False(f.Actions.CanCopySource(Array.Empty<IPathCopyItem>()));
        Assert.False(f.Actions.CanCopySource(new[] { Item("  ", @"D:\t") }));
        Assert.False(f.Actions.CanCopySource(null));
    }

    [Fact]
    public void CanCopyTarget_EnabledOnlyWhenTargetExists()
    {
        var f = new Fixture();
        Assert.True(f.Actions.CanCopyTarget(new[] { Item(@"C:\a", @"D:\a") }));
        Assert.False(f.Actions.CanCopyTarget(new[] { Item(@"C:\a") }));
        Assert.False(f.Actions.CanCopyTarget(new[] { Item(@"C:\a", "  ") }));
        Assert.True(f.Actions.CanCopySourceAndTarget(new[] { Item(@"C:\a") }));
        Assert.True(f.Actions.CanCopySourceAndTarget(new[] { Item(null, @"D:\a") }));
        Assert.False(f.Actions.CanCopySourceAndTarget(Array.Empty<IPathCopyItem>()));
        Assert.True(f.Actions.CanCopyStandard(new[] { Item(@"C:\a", @"D:\a") }));
        Assert.False(f.Actions.CanCopyStandard(null));
    }

    [Fact]
    public void CopySource_AndStandard_SetClipboardAndStatus()
    {
        var f = new Fixture();
        f.Actions.CopySource(new[] { Item(@"C:\a"), Item(@"C:\b", @"D:\b") });
        Assert.Equal(@"C:\a" + Environment.NewLine + @"C:\b", f.Clipboard.Text);
        Assert.Equal(PathCopyActions.CopiedStatus, f.Status);

        f.Actions.CopyStandard(new[] { Item(@"C:\a", @"D:\a"), Item(@"C:\b") });
        Assert.Equal("C:\\a\tD:\\a" + Environment.NewLine + @"C:\b", f.Clipboard.Text);
        Assert.Equal(PathCopyActions.CopiedStatus, f.Status);

        f.Actions.CopySourceAndTarget(new[] { Item(@"C:\a", @"D:\a") });
        Assert.Equal(@"C:\a -> D:\a", f.Clipboard.Text);

        f.Actions.CopyTarget(new[] { Item(@"C:\a", @"D:\a"), Item(@"C:\b") });
        Assert.Equal(@"D:\a", f.Clipboard.Text);
    }

    [Fact]
    public void Copy_WhenClipboardFails_SetsNonFatalStatus()
    {
        var f = new Fixture();
        f.Clipboard.Fail = true;
        f.Actions.CopySource(new[] { Item(@"C:\a") });
        Assert.Null(f.Clipboard.Text);
        Assert.Equal(PathCopyActions.ClipboardFailedStatus, f.Status);
        Assert.True(f.Clipboard.Calls > 0);
    }

    [Fact]
    public void CopyText_Empty_DoesNotCallClipboard()
    {
        var f = new Fixture();
        Assert.False(f.Actions.TryCopy("", out var s));
        Assert.Equal(PathCopyActions.NothingToCopyStatus, s);
        Assert.Equal(PathCopyActions.NothingToCopyStatus, f.Status);
        Assert.Equal(0, f.Clipboard.Calls);
    }

    [Fact]
    public void CanOpen_RequiresExistingPath()
    {
        var f = new Fixture();
        f.Shell.Existing.Add(@"C:\exists");
        f.Shell.Existing.Add(@"D:\target");
        Assert.True(f.Actions.CanOpenSource(new[] { Item(@"C:\exists") }));
        Assert.False(f.Actions.CanOpenSource(new[] { Item(@"C:\missing") }));
        Assert.False(f.Actions.CanOpenSource(new[] { Item(null, @"D:\target") }));
        Assert.True(f.Actions.CanOpenTarget(new[] { Item(@"C:\exists", @"D:\target") }));
        Assert.False(f.Actions.CanOpenTarget(new[] { Item(@"C:\exists") }));
        Assert.False(f.Actions.CanOpenTarget(new[] { Item(@"C:\exists", @"D:\missing") }));
    }

    [Fact]
    public void OpenSource_Junction_OpensFolder_OtherwiseSelects()
    {
        var f = new Fixture();
        f.Shell.Existing.Add(@"C:\Users\me\App");
        f.Shell.Existing.Add(@"C:\Users\me\Junction");
        f.Shell.Junctions.Add(@"C:\Users\me\Junction");

        f.Actions.OpenSource(new[] { Item(@"C:\Users\me\App"), Item(@"C:\Users\me\Junction"), Item(@"C:\missing") });
        Assert.Equal(new[] { ("C:\\Users\\me\\App", "select"), ("C:\\Users\\me\\Junction", "open") }, f.Shell.Calls);
    }

    [Fact]
    public void OpenTarget_SelectsIfExists()
    {
        var f = new Fixture();
        f.Shell.Existing.Add(@"D:\CDriveMigrator\App");
        f.Actions.OpenTarget(new[] { Item(@"C:\App", @"D:\CDriveMigrator\App"), Item(@"C:\b", @"D:\missing") });
        Assert.Equal(new[] { ("D:\\CDriveMigrator\\App", "select") }, f.Shell.Calls);
    }

    private sealed class Fixture
    {
        public FakeClipboard Clipboard { get; } = new();
        public FakeShell Shell { get; } = new();
        public string? Status { get; private set; }
        public PathCopyActions Actions { get; }

        public Fixture() => Actions = new PathCopyActions(Clipboard, Shell, s => Status = s);
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? Text;
        public int Calls;
        public bool Fail;
        public bool TrySetText(string text)
        {
            Calls++;
            if (Fail) return false;
            Text = text;
            return true;
        }
    }

    private sealed class FakeShell : IShellService
    {
        public readonly HashSet<string> Existing = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Junctions = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(string Path, string Action)> Calls = new();
        public bool PathExists(string path) => Existing.Contains(path);
        public bool IsReparsePoint(string path) => Junctions.Contains(path);
        public void OpenFolder(string path) => Calls.Add((path, "open"));
        public void SelectInExplorer(string path) => Calls.Add((path, "select"));
    }
}
