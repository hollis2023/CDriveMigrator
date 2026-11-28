using CDriveMigrator.Core.Migration;

namespace CDriveMigrator.Core.Tests;

public class HandlePathMappingTests
{
    private static readonly IReadOnlyList<(string Device, string DriveRoot)> Map =
        HandlePathMapper.BuildDevicePrefixMap(new[]
        {
            ("C:", @"\Device\HarddiskVolume3"),
            ("D:", @"\Device\HarddiskVolume4"),
            ("E:", @"\Device\HarddiskVolume30"), // 更长的前缀，用于验证最长匹配
        });

    [Fact]
    public void BuildDevicePrefixMap_OrdersByLongestDevicePrefix()
    {
        Assert.Equal(@"\Device\HarddiskVolume30", Map[0].Device);
        Assert.Equal(@"E:\", Map[0].DriveRoot);
        Assert.Contains(Map, x => x.Device == @"\Device\HarddiskVolume3" && x.DriveRoot == @"C:\");
        Assert.Contains(Map, x => x.Device == @"\Device\HarddiskVolume4" && x.DriveRoot == @"D:\");
    }

    [Theory]
    [InlineData(@"\Device\HarddiskVolume3\Users\hollis\AppData\Roaming\Tencent", @"C:\Users\hollis\AppData\Roaming\Tencent")]
    [InlineData(@"\Device\HarddiskVolume3\Users\hollis\AppData\Roaming\Tencent\x.dat", @"C:\Users\hollis\AppData\Roaming\Tencent\x.dat")]
    [InlineData(@"\Device\HarddiskVolume3", @"C:\")]
    [InlineData(@"\Device\HarddiskVolume4\foo", @"D:\foo")]
    [InlineData(@"\Device\HarddiskVolume30\bar", @"E:\bar")] // 不得误匹配成 Volume3 + "0\bar"
    [InlineData(@"C:\Users\hollis\AppData\Roaming\Tencent", @"C:\Users\hollis\AppData\Roaming\Tencent")]
    [InlineData(@"c:\users\hollis\AppData\Roaming\Tencent\", @"C:\users\hollis\AppData\Roaming\Tencent")]
    [InlineData(@"\\?\C:\Users\hollis\AppData\Roaming\Tencent\x.dat", @"C:\Users\hollis\AppData\Roaming\Tencent\x.dat")]
    [InlineData(@"\??\C:\Users\hollis\AppData\Roaming\Tencent\x.dat", @"C:\Users\hollis\AppData\Roaming\Tencent\x.dat")]
    public void ToDosPath_ConvertsNtAndDosForms(string input, string expected)
    {
        Assert.Equal(expected, HandlePathMapper.ToDosPath(input, Map));
    }

    [Fact]
    public void ToDosPath_UnknownDevice_ReturnsNull()
    {
        Assert.Null(HandlePathMapper.ToDosPath(@"\Device\HarddiskVolume99\Users\x", Map));
        Assert.Null(HandlePathMapper.ToDosPath(""));
    }

    [Theory]
    [InlineData(@"C:\Users\hollis\AppData\Roaming\Tencent", @"C:\Users\hollis\AppData\Roaming\Tencent", true)]
    [InlineData(@"C:\Users\hollis\AppData\Roaming\Tencent\WeChat\x.dat", @"C:\Users\hollis\AppData\Roaming\Tencent", true)]
    [InlineData(@"C:\Users\hollis\AppData\Roaming\Tencent\", @"C:\Users\hollis\AppData\Roaming\Tencent", true)]
    [InlineData(@"c:\USERS\hollis\AppData\Roaming\Tencent\foo", @"C:\Users\hollis\AppData\Roaming\Tencent", true)]
    [InlineData(@"C:\Users\hollis\AppData\Roaming\TencentExtra", @"C:\Users\hollis\AppData\Roaming\Tencent", false)]
    [InlineData(@"C:\Users\hollis\AppData\Roaming", @"C:\Users\hollis\AppData\Roaming\Tencent", false)]
    [InlineData(@"D:\Tencent\x", @"C:\Users\hollis\AppData\Roaming\Tencent", false)]
    [InlineData(@"\Device\HarddiskVolume3\Users\hollis\AppData\Roaming\Tencent\x.dat", @"C:\Users\hollis\AppData\Roaming\Tencent", true)]
    [InlineData(@"C:\Users\WK\AppData\Roaming\Tencent\Androws\db\foo.db-wal", @"C:\Users\WK\AppData\Roaming\Tencent", true)]
    [InlineData(@"\Device\HarddiskVolume3\Users\WK\AppData\Roaming\Tencent\Androws\db\foo.db", @"C:\Users\WK\AppData\Roaming\Tencent", true)]
    [InlineData(@"\Device\HarddiskVolume4\Users\hollis\AppData\Roaming\Tencent\x.dat", @"C:\Users\hollis\AppData\Roaming\Tencent", false)]
    [InlineData(@"\\?\C:\Users\hollis\AppData\Roaming\Tencent\x.dat", @"C:\Users\hollis\AppData\Roaming\Tencent", true)]
    public void MatchesDirectory_CaseInsensitiveNormalized(string handle, string dir, bool expected)
    {
        Assert.Equal(expected, HandlePathMapper.MatchesDirectory(handle, dir, Map));
    }

    [Fact]
    public void MatchesDirectory_UnmappedDevice_IsFalse()
    {
        Assert.False(HandlePathMapper.MatchesDirectory(@"\Device\UnknownVolume\foo", @"C:\foo", Map));
        Assert.False(HandlePathMapper.MatchesDirectory("", @"C:\foo", Map));
        Assert.False(HandlePathMapper.MatchesDirectory(@"C:\foo", "", Map));
    }

    [Fact]
    public void ProtectedHints_Explorer_SuggestsClosingFolderWindows()
    {
        var holders = new[] { new ProcessRef(1234, "explorer", @"C:\Windows\explorer.exe", "lock") };
        var hint = OccupancyHints.ForProtectedHolders(holders);
        Assert.Contains("explorer", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("资源管理器", hint);
        Assert.Contains("窗口", hint);
        Assert.True(KnownAppProcesses.IsProtectedFromKill("explorer"));
    }

    [Fact]
    public void ProtectedHints_MsMpEng_SuggestsDefenderCfa()
    {
        var holders = new[] { new ProcessRef(888, "MsMpEng", @"C:\Program Files\Windows Defender\MsMpEng.exe", "lock") };
        var hint = OccupancyHints.ForProtectedHolders(holders);
        Assert.Contains("Defender", hint);
        Assert.Contains("受控文件夹访问", hint);
        Assert.True(KnownAppProcesses.IsProtectedFromKill("MsMpEng"));
        Assert.True(OccupancyHints.IsDefenderProcess("MsMpEng"));
    }

    [Fact]
    public void ProtectedHints_Svchost_SuggestsIndexerRetry()
    {
        var holders = new[] { new ProcessRef(500, "svchost", @"C:\Windows\System32\svchost.exe", "lock") };
        var hint = OccupancyHints.ForProtectedHolders(holders);
        Assert.Contains("svchost", hint);
        Assert.Contains("索引", hint);
        Assert.True(KnownAppProcesses.IsProtectedFromKill("svchost"));
    }

    [Fact]
    public void ProtectedHints_OrdinaryApp_IsEmpty()
    {
        var holders = new[] { new ProcessRef(42, "WeChatAppEx", @"C:\Users\hollis\AppData\Roaming\Tencent\WeChat.exe", "lock") };
        Assert.Equal("", OccupancyHints.ForProtectedHolders(holders));
        Assert.False(KnownAppProcesses.IsProtectedFromKill("WeChatAppEx"));
    }

    [Fact]
    public void ProtectedFiltering_ClassifiesKillableVsProtected()
    {
        var holders = new[]
        {
            new ProcessRef(1, "explorer", null, "a"),
            new ProcessRef(2, "WeChat", null, "b"),
            new ProcessRef(3, "MsMpEng", null, "c"),
            new ProcessRef(4, "svchost", null, "d"),
            new ProcessRef(5, "CDriveMigrator.Helper", null, "e"),
        };
        var protectedOnes = holders.Where(p => KnownAppProcesses.IsProtectedFromKill(p.Name)).Select(p => p.Name).ToList();
        var others = holders.Where(p => !KnownAppProcesses.IsProtectedFromKill(p.Name)).Select(p => p.Name).ToList();
        Assert.Equal(new[] { "explorer", "MsMpEng", "svchost", "CDriveMigrator.Helper" }, protectedOnes);
        Assert.Equal(new[] { "WeChat" }, others);
    }
}
