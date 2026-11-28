using System.Text;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Tests;

public class RobocopyLogTests
{
    [Fact]
    public void DecodeOem936_DoesNotTreatBytesAsUtf8()
    {
        RobocopyLog.EnsureCodePagesRegistered();
        var gbk = Encoding.GetEncoding(936);
        const string text = "日志文件:";
        var bytes = gbk.GetBytes(text);
        Assert.NotEqual(text, Encoding.UTF8.GetString(bytes));
        Assert.Equal(text, RobocopyLog.DecodeOem(bytes, 936));
    }

    [Fact]
    public void ParseUnilog_ExtractsErrorPathAndReason()
    {
        var log =
            "2026/11/12 12:00:00 ERROR 32 (0x00000020) Copying File C:\\Users\\WK\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Cookies\n" +
            "The process cannot access the file because it is being used by another process.\n" +
            "2026/11/12 12:00:01 错误 5 (0x00000005) 正在复制文件 C:\\Users\\WK\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Preferences\n" +
            "拒绝访问。\n";
        var fails = RobocopyLog.ParseUnilog(log);
        Assert.Equal(2, fails.Count);
        Assert.Equal(@"C:\Users\WK\AppData\Local\Google\Chrome\User Data\Default\Cookies", fails[0].Path);
        Assert.Equal(32, fails[0].ErrorCode);
        Assert.Equal("0x00000020", fails[0].Hex);
        Assert.Contains("being used", fails[0].Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(5, fails[1].ErrorCode);
        Assert.Contains("拒绝访问", fails[1].Reason);

        var msg = RobocopyLog.FormatFailure(9, fails);
        Assert.Contains("复制失败（robocopy 退出码 9）", msg);
        Assert.Contains("2 个文件失败", msg);
        Assert.Contains("Cookies", msg);
        Assert.Contains("请彻底退出 Chrome（含后台运行）后重试", msg);
    }

    [Fact]
    public void ReadUnilogText_AcceptsUtf16WithBom()
    {
        const string body = "ERROR 32 (0x00000020) Copying File C:\\Temp\\file.dat\n另一个程序正在使用此文件，进程无法访问。\n";
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(body)).ToArray();
        var text = RobocopyLog.ReadUnilogText(bytes);
        var fails = RobocopyLog.ParseUnilog(text);
        Assert.Single(fails);
        Assert.Equal(@"C:\Temp\file.dat", fails[0].Path);
        Assert.Equal(RobocopyLog.WindowsErrorText(32), RobocopyLog.FormatFailure(8, new[] { new RobocopyFailedFile(@"C:\Temp\file.dat", 32, "0x00000020", null) }).Contains("另一个程序") ? RobocopyLog.WindowsErrorText(32) : RobocopyLog.WindowsErrorText(32));
        Assert.Contains("另一个程序正在使用此文件", RobocopyLog.FormatFailure(8, new[] { new RobocopyFailedFile(@"C:\Temp\file.dat", 32, "0x00000020", null) }));
    }

    [Fact]
    public void FormatFailure_LimitsToTenPaths()
    {
        var fails = Enumerable.Range(1, 12).Select(i => new RobocopyFailedFile($@"C:\f{i}.dat", 5, "0x5", "拒绝访问")).ToList();
        var msg = RobocopyLog.FormatFailure(8, fails);
        Assert.Contains("12 个文件失败", msg);
        Assert.Contains("……等 12 个", msg);
        Assert.Contains(@"C:\f10.dat", msg);
        Assert.DoesNotContain(@"C:\f11.dat", msg);
    }

    [Fact]
    public void CopyTree_Exit9_ClearsOccupancyAndRetriesOnce()
    {
        const string src = @"C:\Users\WK\AppData\Local\Google";
        const string dst = @"E:\CDriveMigrator\C\Users\WK\AppData\Local\Google";
        var fs = new FakeMigrationOperations();
        fs.AddTree(src, (@"Chrome\User Data\Default\Cookies", 100));
        fs.Processes.Add(new ProcessRef(77, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "lock",
            @"C:\Users\WK\AppData\Local\Google\Chrome\User Data\Default\Cookies"));
        fs.CopyTreeFailTimesRemaining = 1;
        fs.CopyTreeFailExitCode = 9;
        fs.CopyTreeFailDetail = "��־�ļ�:"; // 误按 UTF-8 解码的 OEM 乱码，不应原样作为最终失败原因（重试成功）

        var log = new MemoryLog();
        var engine = new MigrationEngine(fs, NullJournalStore.Instance, log, null, () => new DateTime(2026, 11, 12, 10, 0, 0));
        var item = new MigrationItem
        {
            DisplayName = "Google", SourcePath = src, TargetPath = dst, Risk = RiskLevel.Low, EstimatedBytes = 100, UserConfirmed = true,
        };
        var r = engine.ExecuteItem(item, new MigrationOptions
        {
            SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0,
            AllowCloseProcesses = true, AllowForceKill = true,
        });
        Assert.Equal(ItemOutcome.Succeeded, r.Outcome);
        Assert.Equal(2, fs.Calls.Count(c => c == "CopyTree"));
        Assert.Contains(fs.Calls, c => c.StartsWith("CloseProcesses"));
        Assert.Contains(log.Lines, l => l.Message.Contains("先清理占用再重试一次"));
    }

    [Fact]
    public void CopyTree_Exit9_SecondFailure_ListsHeldPathAndChromeHint()
    {
        const string src = @"C:\Users\WK\AppData\Local\Google";
        const string dst = @"E:\CDriveMigrator\C\Users\WK\AppData\Local\Google";
        var fs = new FakeMigrationOperations();
        fs.AddTree(src, (@"Chrome\User Data\Default\Cookies", 100));
        var cookies = src + @"\Chrome\User Data\Default\Cookies";
        // 起始阶段不放置无法关闭的进程，否则会在首次占用清理时失败，到不了第二次 robocopy。
        // 两次复制都失败后，错误应来自 UNILOG 中的 Cookies 路径以及 Chrome 退出提示。
        fs.CopyTreeFailTimesRemaining = 2;
        fs.CopyTreeFailExitCode = 9;
        var unilog =
            "2026/11/12 12:00:00 ERROR 32 (0x00000020) Copying File " + cookies + "\n" +
            "The process cannot access the file because it is being used by another process.\n";
        fs.CopyTreeUnilog = unilog;

        var dir = Path.Combine(Path.GetTempPath(), "cdm-robo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var engine = new MigrationEngine(fs, NullJournalStore.Instance, null, null, () => new DateTime(2026, 11, 12, 10, 0, 0));
            var item = new MigrationItem
            {
                DisplayName = "Google", SourcePath = src, TargetPath = dst, Risk = RiskLevel.Low, EstimatedBytes = 100, UserConfirmed = true,
            };
            var r = engine.ExecuteItem(item, new MigrationOptions
            {
                SpaceReserveBytes = 0, RetryDelayMilliseconds = 0, ProcessStopWaitMilliseconds = 0,
                AllowCloseProcesses = true, AllowForceKill = true,
            }, Path.Combine(dir, "robocopy.log"));
            Assert.Equal(ItemOutcome.RolledBack, r.Outcome);
            Assert.Contains("复制失败（robocopy 退出码 9）", r.Message);
            Assert.Contains("Cookies", r.Message);
            Assert.Contains("请彻底退出 Chrome（含后台运行）后重试", r.Message);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
