using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Cleanup;

/// <summary>只包含可安全重建的类别。默认勾选的项目都是"删除后由系统/程序自动重建"的。</summary>
public static class CleanupCatalog
{
    public static IReadOnlyList<CleanupCategory> Build(KnownRoots r)
    {
        string L(params string[] rel) => WinPath.Combine(new[] { r.LocalAppData }.Concat(rel).ToArray());
        var list = new List<CleanupCategory>
        {
            new()
            {
                Id = "user-temp", Name = "用户临时文件",
                Description = "%TEMP% 中超过 24 小时未修改的文件；正在使用的文件会被跳过",
                DefaultSelected = true,
                Targets = new[] { new CleanupTarget { RootPattern = r.TempDir ?? L("Temp"), MinAgeHours = 24 } },
            },
            new()
            {
                Id = "thumbnail-cache", Name = "缩略图/图标缓存",
                Description = "资源管理器缩略图数据库（thumbcache_*.db），会自动重建；被资源管理器占用的文件会被跳过",
                DefaultSelected = true,
                Targets = new[]
                {
                    new CleanupTarget { RootPattern = L("Microsoft", "Windows", "Explorer"), FilePattern = "thumbcache_*.db", Recursive = false, RemoveEmptyDirectories = false },
                },
            },
            new()
            {
                Id = "crash-dumps", Name = "程序崩溃转储",
                Description = "%LOCALAPPDATA%\\CrashDumps 与 Windows 错误报告存档",
                DefaultSelected = true,
                Targets = new[]
                {
                    new CleanupTarget { RootPattern = L("CrashDumps") },
                    new CleanupTarget { RootPattern = L("Microsoft", "Windows", "WER", "ReportArchive") },
                    new CleanupTarget { RootPattern = L("Microsoft", "Windows", "WER", "ReportQueue"), MinAgeHours = 24 },
                },
            },
            new()
            {
                Id = "shader-cache", Name = "显卡着色器缓存",
                Description = "DirectX/NVIDIA/AMD 着色器缓存，会自动重建；首次启动游戏可能稍慢",
                DefaultSelected = false,
                Targets = new[]
                {
                    new CleanupTarget { RootPattern = L("D3DSCache") },
                    new CleanupTarget { RootPattern = L("NVIDIA", "DXCache") },
                    new CleanupTarget { RootPattern = L("NVIDIA", "GLCache") },
                    new CleanupTarget { RootPattern = L("AMD", "DxCache") },
                },
            },
            new()
            {
                Id = "edge-cache", Name = "Microsoft Edge 缓存（可选）",
                Description = "仅网页缓存（Cache/Code Cache/GPUCache），不含 Cookie、密码、历史；需先关闭 Edge",
                BlockingProcesses = new[] { "msedge" },
                Targets = BrowserTargets(L("Microsoft", "Edge", "User Data")),
            },
            new()
            {
                Id = "chrome-cache", Name = "Google Chrome 缓存（可选）",
                Description = "仅网页缓存（Cache/Code Cache/GPUCache），不含 Cookie、密码、历史；需先关闭 Chrome",
                BlockingProcesses = new[] { "chrome" },
                Targets = BrowserTargets(L("Google", "Chrome", "User Data")),
            },
            new()
            {
                Id = "firefox-cache", Name = "Firefox 缓存（可选）",
                Description = "仅 cache2 网页缓存；需先关闭 Firefox",
                BlockingProcesses = new[] { "firefox" },
                Targets = new[] { new CleanupTarget { RootPattern = L("Mozilla", "Firefox", "Profiles", "*", "cache2") } },
            },
            new()
            {
                Id = "windows-temp", Name = "Windows 临时文件（需管理员）",
                Description = "C:\\Windows\\Temp 中超过 3 天未修改的文件；通过管理员 Helper 执行",
                RequiresAdmin = true,
                Targets = new[] { new CleanupTarget { RootPattern = WinPath.Combine(r.WindowsDir, "Temp"), MinAgeHours = 72 } },
            },
        };
        return list;
    }

    private static IReadOnlyList<CleanupTarget> BrowserTargets(string userData) => new[]
    {
        new CleanupTarget { RootPattern = WinPath.Combine(userData, "*", "Cache") },
        new CleanupTarget { RootPattern = WinPath.Combine(userData, "*", "Code Cache") },
        new CleanupTarget { RootPattern = WinPath.Combine(userData, "*", "GPUCache") },
    };

    /// <summary>清理引擎允许触碰的根目录（白名单）。</summary>
    public static IReadOnlyList<string> AllowedRoots(KnownRoots r) => new[]
    {
        r.TempDir ?? WinPath.Combine(r.LocalAppData, "Temp"),
        r.LocalAppData,
        WinPath.Combine(r.WindowsDir, "Temp"),
    };
}
