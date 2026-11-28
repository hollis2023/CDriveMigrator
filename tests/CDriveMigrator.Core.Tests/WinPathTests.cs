using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Tests;

public class WinPathTests
{
    [Theory]
    [InlineData(@"c:\users\me\", @"C:\users\me")]
    [InlineData(@"C:/Users//me/AppData/", @"C:\Users\me\AppData")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"c:", @"C:\")]
    [InlineData(@"\\?\C:\Program Files\App", @"C:\Program Files\App")]
    [InlineData(@"\??\D:\Moved\App", @"D:\Moved\App")]
    [InlineData(@"C:\a\b\..\c\.\d", @"C:\a\c\d")]
    [InlineData(@"C:\..\..\x", @"C:\x")]
    public void Normalize_Works(string input, string expected) => Assert.Equal(expected, WinPath.Normalize(input));

    [Fact]
    public void IsSameOrUnder_IsCaseInsensitive_AndSegmentAware()
    {
        Assert.True(WinPath.IsSameOrUnder(@"c:\program files\App\bin", @"C:\Program Files"));
        Assert.True(WinPath.IsSameOrUnder(@"C:\Program Files", @"C:\Program Files\"));
        // 前缀陷阱：Program Files (x86) 不在 Program Files 之下
        Assert.False(WinPath.IsSameOrUnder(@"C:\Program Files (x86)\App", @"C:\Program Files"));
        Assert.False(WinPath.IsSameOrUnder(@"D:\Program Files\App", @"C:\Program Files"));
        Assert.True(WinPath.IsSameOrUnder(@"C:\anything", @"C:\"));
    }

    [Fact]
    public void DriveRoot_And_Relative()
    {
        Assert.Equal(@"C:\", WinPath.GetDriveRoot(@"c:\x\y"));
        Assert.Null(WinPath.GetDriveRoot(@"\\server\share\x"));
        Assert.True(WinPath.IsDriveRoot(@"D:\"));
        Assert.False(WinPath.IsDriveRoot(@"D:\x"));
        Assert.Equal(new[] { "AppData", "Local", "Foo" }, WinPath.RelativeSegments(@"C:\Users\me\AppData\Local\Foo", @"C:\Users\me"));
        Assert.Empty(WinPath.RelativeSegments(@"C:\Other", @"C:\Users\me"));
    }

    [Fact]
    public void Combine_ResolvesParent()
    {
        Assert.Equal(@"C:\Users", WinPath.Combine(@"C:\Users\me", ".."));
        Assert.Equal(@"D:\Target\C\Program Files\App", WinPath.Combine(@"D:\Target", "C", "Program Files", "App"));
    }

    [Theory]
    [InlineData(@"C:\a%PATH%b", true)]
    [InlineData("C:\\a\"b", true)]
    [InlineData(@"C:\Program Files (x86)\Tencent\微信", false)]
    [InlineData(@"C:\a&b", false)]
    public void UnsafeChars(string path, bool expected) => Assert.Equal(expected, WinPath.ContainsUnsafeShellChars(path));
}
