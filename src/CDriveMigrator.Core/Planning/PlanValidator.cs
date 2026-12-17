using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Risk;

namespace CDriveMigrator.Core.Planning;

public enum IssueSeverity { Warning, Error }

public sealed record PlanIssue(Guid? ItemId, IssueSeverity Severity, string Code, string Message);

public sealed record PlanValidationResult(IReadOnlyList<PlanIssue> Issues)
{
    public bool IsValid => Issues.All(i => i.Severity != IssueSeverity.Error);
    public IEnumerable<PlanIssue> ErrorsFor(Guid itemId) => Issues.Where(i => i.ItemId == itemId && i.Severity == IssueSeverity.Error);
    public bool ItemIsValid(Guid itemId) => !ErrorsFor(itemId).Any() && !Issues.Any(i => i.ItemId == null && i.Severity == IssueSeverity.Error);
}

/// <summary>
/// 迁移计划校验：UI 生成计划时调用一次，管理员 Helper 执行前再调用一次（纵深防御）。
/// </summary>
public sealed class PlanValidator
{
    public const int MaxPathLength = 240;
    private static readonly string[] AllowedTargetFileSystems = { "NTFS", "ReFS" };

    private readonly KnownRoots _roots;
    private readonly RiskRuleEngine _rules;

    public PlanValidator(KnownRoots roots, RiskRuleEngine rules)
    {
        _roots = roots;
        _rules = rules;
    }

    public PlanValidationResult Validate(MigrationPlan plan, IPlanEnvironment env)
    {
        var issues = new List<PlanIssue>();
        if (plan.Items.Count == 0)
            issues.Add(new PlanIssue(null, IssueSeverity.Error, "P-EMPTY", "计划中没有任何项目"));

        if (plan.Items.Select(i => i.Id).Distinct().Count() != plan.Items.Count)
            issues.Add(new PlanIssue(null, IssueSeverity.Error, "P-DUP-ID", "计划中存在重复的项目 ID"));

        foreach (var item in plan.Items)
            ValidateItem(plan, item, env, issues);

        ValidateOverlaps(plan, issues);
        ValidateSpace(plan, env, issues);
        return new PlanValidationResult(issues);
    }

    private void ValidateItem(MigrationPlan plan, MigrationItem item, IPlanEnvironment env, List<PlanIssue> issues)
    {
        void Err(string code, string msg) => issues.Add(new PlanIssue(item.Id, IssueSeverity.Error, code, msg));
        void Warn(string code, string msg) => issues.Add(new PlanIssue(item.Id, IssueSeverity.Warning, code, msg));

        var src = item.SourcePath;
        var dst = item.TargetPath;

        if (!WinPath.IsFullyQualified(src)) { Err("S-NOT-QUALIFIED", "源路径不是完整的盘符路径"); return; }
        if (!WinPath.IsFullyQualified(dst) || WinPath.IsUnc(dst)) { Err("T-NOT-QUALIFIED", "目标路径必须是本地盘符路径（不支持网络路径）"); return; }
        if (WinPath.ContainsUnsafeShellChars(src) || WinPath.ContainsUnsafeShellChars(dst))
            Err("P-UNSAFE-CHARS", "路径包含 % \" | < > * ? 等字符，MVP 不处理此类路径");
        if (WinPath.IsDriveRoot(src)) Err("S-DRIVE-ROOT", "不能迁移整个盘符根目录");
        if (WinPath.IsDriveRoot(dst)) Err("T-DRIVE-ROOT", "目标不能是盘符根目录，请选择一个子文件夹");

        // 风险：以规则引擎重新评估为准，防止计划文件被降级
        var assessed = _rules.Assess(src);
        if (!assessed.CanMigrate || item.Risk == RiskLevel.DoNotMigrate)
            Err("R-DO-NOT-MIGRATE", "该目录属于\"不迁\"类别：" + (assessed.CanMigrate ? string.Join("；", item.RiskReasons) : assessed.ReasonText));
        else if (assessed.Level > item.Risk)
            Err("R-DOWNGRADED", $"计划中的风险等级（{item.Risk.ToDisplay()}）低于规则评估（{assessed.Level.ToDisplay()}），请重新扫描生成计划");

        var effective = assessed.Level > item.Risk ? assessed.Level : item.Risk;
        if (plan.Mode == ExecutionMode.OneClickLowRisk && effective != RiskLevel.Low)
            Err("M-ONECLICK-LOW-ONLY", "一键执行只允许低风险项；中/高风险请逐项确认后执行");
        if (effective is RiskLevel.Medium or RiskLevel.High && !item.UserConfirmed)
            Err("M-NEEDS-CONFIRM", $"{effective.ToDisplay()}风险项需要用户单独确认");

        if (src.Length > MaxPathLength || dst.Length > MaxPathLength)
            Warn("P-LONG-PATH", "路径较长，部分旧程序可能无法处理");

        // 源
        var srcDrive = WinPath.GetDriveRoot(src);
        if (!string.Equals(srcDrive, _roots.SystemDrive, StringComparison.OrdinalIgnoreCase))
            Err("S-NOT-SYSTEM-DRIVE", "源目录不在系统盘");
        if (!env.DirectoryExists(src)) Err("S-NOT-FOUND", "源目录不存在");
        else if (env.IsReparsePoint(src)) Err("S-IS-REPARSE", "源目录已经是联接/符号链接（可能已迁移）");
        else if (ChromeCachePaths.Identify(src, _roots).HasValue && ChromeCachePaths.HasLinkedParent(src, env.IsReparsePoint))
            Err("S-LINKED-PARENT", "Chrome 缓存的上级目录已经迁移或是链接，请在已有迁移记录中管理");

        // 目标
        var dstDrive = WinPath.GetDriveRoot(dst);
        if (string.Equals(srcDrive, dstDrive, StringComparison.OrdinalIgnoreCase))
            Err("T-SAME-DRIVE", "目标与源在同一个盘，迁移没有意义");
        if (WinPath.IsSameOrUnder(dst, src)) Err("T-INSIDE-SOURCE", "目标位于源目录内部");
        if (WinPath.IsSameOrUnder(src, dst)) Err("S-INSIDE-TARGET", "源目录位于目标目录内部");

        if (dstDrive != null)
        {
            var drive = env.GetDrive(dstDrive);
            if (drive is null || !drive.IsReady) Err("T-DRIVE-NOT-READY", $"目标盘 {dstDrive} 不可用");
            else
            {
                if (drive.Kind != DriveKind.Fixed)
                    Err("T-DRIVE-NOT-FIXED", $"目标盘 {dstDrive} 不是本地固定磁盘（{drive.Kind}），拔出后程序将无法运行");
                if (!AllowedTargetFileSystems.Contains(drive.FileSystem, StringComparer.OrdinalIgnoreCase))
                    Err("T-FILESYSTEM", $"目标盘文件系统为 {drive.FileSystem}，需要 NTFS 或 ReFS 以保留权限与属性");
            }
        }

        if (env.FileExists(dst)) Err("T-IS-FILE", "目标路径已存在同名文件");
        else if (env.DirectoryExists(dst))
        {
            if (env.IsReparsePoint(dst)) Err("T-IS-REPARSE", "目标路径是联接/链接");
            else if (!env.IsDirectoryEmpty(dst)) Err("T-NOT-EMPTY", "目标文件夹已存在且非空，为避免覆盖，请选择空文件夹");
        }

        var targetRisk = WinPath.IsSameOrUnder(dst, _roots.SystemDrive);
        if (targetRisk) Err("T-ON-SYSTEM-DRIVE", "目标不能在系统盘");
    }

    private static void ValidateOverlaps(MigrationPlan plan, List<PlanIssue> issues)
    {
        var items = plan.Items;
        for (int i = 0; i < items.Count; i++)
        for (int j = i + 1; j < items.Count; j++)
        {
            var a = items[i];
            var b = items[j];
            if (WinPath.IsSameOrUnder(a.SourcePath, b.SourcePath) || WinPath.IsSameOrUnder(b.SourcePath, a.SourcePath))
                issues.Add(new PlanIssue(b.Id, IssueSeverity.Error, "P-OVERLAP-SOURCE", $"与 \"{a.DisplayName}\" 的源目录互相包含，只能选其一"));
            if (WinPath.IsSameOrUnder(a.TargetPath, b.TargetPath) || WinPath.IsSameOrUnder(b.TargetPath, a.TargetPath))
                issues.Add(new PlanIssue(b.Id, IssueSeverity.Error, "P-OVERLAP-TARGET", $"与 \"{a.DisplayName}\" 的目标目录冲突"));
        }
    }

    private static void ValidateSpace(MigrationPlan plan, IPlanEnvironment env, List<PlanIssue> issues)
    {
        foreach (var group in plan.Items.GroupBy(i => WinPath.GetDriveRoot(i.TargetPath) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            if (group.Key.Length == 0) continue;
            var drive = env.GetDrive(group.Key);
            if (drive is null || !drive.IsReady) continue;
            var need = (long)(group.Sum(i => i.EstimatedBytes) * plan.Options.SpaceSafetyFactor) + plan.Options.SpaceReserveBytes;
            if (need > drive.FreeBytes)
                issues.Add(new PlanIssue(null, IssueSeverity.Error, "T-NO-SPACE",
                    $"目标盘 {group.Key} 空间不足：需要约 {Scanning.SizeFormatter.Format(need)}（含余量），可用 {Scanning.SizeFormatter.Format(drive.FreeBytes)}"));
        }
    }
}
