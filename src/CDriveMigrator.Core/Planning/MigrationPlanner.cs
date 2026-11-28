using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Planning;

/// <summary>由扫描结果生成计划项。目标路径 = 目标根\C\原相对路径，保证不同来源不会冲突、并便于人工辨认。</summary>
public static class MigrationPlanner
{
    public static string BuildTargetPath(string sourcePath, string targetRoot)
    {
        var src = WinPath.Normalize(sourcePath);
        var drive = WinPath.GetDriveRoot(src) ?? throw new ArgumentException("源路径缺少盘符", nameof(sourcePath));
        var driveLetter = drive[..1];
        var rel = WinPath.RelativeSegments(src, drive);
        return WinPath.Combine(new[] { WinPath.Normalize(targetRoot), driveLetter }.Concat(rel).ToArray());
    }

    public static MigrationItem CreateItem(ScanItem scan, string targetRoot, bool userConfirmed = false) => new()
    {
        DisplayName = scan.Name,
        SourcePath = WinPath.Normalize(scan.Path),
        TargetPath = BuildTargetPath(scan.Path, targetRoot),
        Risk = scan.Risk.Level,
        RiskReasons = scan.Risk.Reasons,
        EstimatedBytes = scan.Stats.TotalBytes,
        UserConfirmed = userConfirmed,
    };
}
