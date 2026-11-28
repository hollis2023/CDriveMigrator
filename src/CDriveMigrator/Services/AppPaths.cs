using System.IO;

namespace CDriveMigrator.Services;

/// <summary>所有运行时数据都放在 %LOCALAPPDATA%\CDriveMigrator，便于用户查看与删除。</summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDriveMigrator");
    public static string JobsDir => Path.Combine(Root, "jobs");
    public static string LogsDir => Path.Combine(Root, "logs");
    public static string RecordsFile => Path.Combine(Root, "records.json");
    public static string TodayLog => Path.Combine(LogsDir, $"app-{DateTime.Now:yyyyMMdd}.log");
    public static string HelperExe => Path.Combine(AppContext.BaseDirectory, "CDriveMigrator.Helper.exe");
}
