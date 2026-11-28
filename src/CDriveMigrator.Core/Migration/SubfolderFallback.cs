using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Migration;

/// <summary>
/// 顶层目录改名被自我保护驱动等不可见占用锁住时，改为逐个迁移符合条件的大子目录。
/// 纯规则，不访问文件系统，便于单测。
/// </summary>
public static class SubfolderFallback
{
    public const long DefaultMinBytes = 50L * 1024 * 1024;
    public const int MaxDepthFromOriginal = 2;

    /// <summary>
    /// 目录名包含这些片段则视为保护组件，跳过（大小写不敏感）。
    /// 保守：宁可少迁，也不去碰自我保护/管家/漏洞防护组件。
    /// </summary>
    public static readonly string[] ProtectedComponentNameParts =
    {
        "Protect", "QQPCMgr", "QQPCRTP", "TSVulFw", "QMDL", "TxGameAssistant", "TxBugReport",
    };

    public static bool IsProtectedComponentName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (var part in ProtectedComponentNameParts)
        {
            if (name.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 仅在「改名拒绝访问，且没有可结束的占用进程」（无占用，或全是受保护/不可杀进程）时触发。
    /// </summary>
    public static bool ShouldTrigger(MigrationOptions options, Exception? failure, int fallbackDepth, long failedItemBytes)
    {
        if (options is null || !options.AllowSubfolderFallback) return false;
        if (failure is not RenameAccessDeniedException denied || !denied.AllHoldersUnkillable) return false;
        if (fallbackDepth <= 0) return true;
        // 再深入一层：仅当该子目录足够大（默认阈值 × 4），且不超过最大深度
        if (fallbackDepth >= MaxDepthFromOriginal) return false;
        var min = options.SubfolderFallbackMinBytes > 0 ? options.SubfolderFallbackMinBytes : DefaultMinBytes;
        return failedItemBytes >= checkedMin(min, 4);
    }

    private static long checkedMin(long minBytes, int factor)
    {
        try { return checked(minBytes * factor); }
        catch (OverflowException) { return long.MaxValue; }
    }

    public static bool CanRecurseDeeper(int currentDepth) => currentDepth < MaxDepthFromOriginal;

    public static (IReadOnlyList<SubfolderCandidate> Candidates, IReadOnlyList<SubfolderSkip> Skipped)
        Select(IEnumerable<SubfolderEntry> children, long minBytes, Func<string, RiskAssessment>? reassess = null)
    {
        if (minBytes <= 0) minBytes = DefaultMinBytes;
        var candidates = new List<SubfolderCandidate>();
        var skipped = new List<SubfolderSkip>();
        foreach (var child in children)
        {
            var name = string.IsNullOrEmpty(child.Name) ? WinPath.GetName(child.Path) : child.Name;
            if (child.IsReparse)
            {
                skipped.Add(new SubfolderSkip(name, child.Path, "已是联接，跳过"));
                continue;
            }
            if (IsProtectedComponentName(name))
            {
                skipped.Add(new SubfolderSkip(name, child.Path, "保护组件"));
                continue;
            }
            if (child.DriverFiles > 0)
            {
                skipped.Add(new SubfolderSkip(name, child.Path, $"含 {child.DriverFiles} 个驱动文件（.sys）"));
                continue;
            }
            if (child.Bytes < minBytes)
            {
                skipped.Add(new SubfolderSkip(name, child.Path, $"小于 {SizeFormatter.Format(minBytes)}"));
                continue;
            }
            if (reassess != null)
            {
                var risk = reassess(child.Path);
                if (!risk.CanMigrate)
                {
                    skipped.Add(new SubfolderSkip(name, child.Path, "风险复核为不迁：" + risk.ReasonText));
                    continue;
                }
            }
            candidates.Add(new SubfolderCandidate(name, child.Path, child.Bytes));
        }
        return (candidates, skipped);
    }

    /// <summary>统计叶子结果（若某子目录又拆分，计入其孙目录）。</summary>
    public static IReadOnlyList<ItemResult> FlattenLeaves(IEnumerable<ItemResult> results)
    {
        var list = new List<ItemResult>();
        void Walk(ItemResult r)
        {
            if (r.ChildResults is { Count: > 0 })
            {
                foreach (var c in r.ChildResults) Walk(c);
                return;
            }
            list.Add(r);
        }
        foreach (var r in results) Walk(r);
        return list;
    }

    public static ItemOutcome ParentOutcome(int migrated, int failed) =>
        migrated > 0 && failed == 0 ? ItemOutcome.Succeeded
        : migrated > 0 ? ItemOutcome.PartialSuccess
        : ItemOutcome.RolledBack;

    /// <summary>生成给用户看的中文汇总（结果对话框与父项 Message）。</summary>
    public static string Summarize(IReadOnlyList<ItemResult> attempted, IReadOnlyList<SubfolderSkip> skipped, bool cancelled = false)
    {
        var leaves = FlattenLeaves(attempted);
        var migrated = leaves.Where(r => r.Outcome is ItemOutcome.Succeeded or ItemOutcome.PartialSuccess).ToList();
        var failed = leaves.Where(r => r.Outcome is ItemOutcome.RolledBack or ItemOutcome.RollbackFailed).ToList();
        var cancelledItems = leaves.Where(r => r.Outcome == ItemOutcome.Skipped).ToList();
        var bytes = migrated.Sum(r => r.BytesMoved);
        var skipCount = skipped.Count + cancelledItems.Count;

        var skipReasons = skipped
            .GroupBy(s => s.Reason, StringComparer.Ordinal)
            .Select(g => string.Join("、", g.Select(x => x.Name)) + "（" + g.Key + "）")
            .ToList();
        if (cancelledItems.Count > 0)
            skipReasons.Add(string.Join("、", cancelledItems.Select(c => c.DisplayName)) + "（已取消）");

        var msg = $"部分迁移：已迁 {migrated.Count} 个子目录（{SizeFormatter.Format(bytes)}），跳过 {skipCount} 个" +
                  (skipReasons.Count > 0 ? $"（{string.Join("；", skipReasons)}）" : "") +
                  $"，失败 {failed.Count} 个";
        if (failed.Count > 0)
            msg += "：" + string.Join("；", failed.Select(f => $"{f.DisplayName}（{TrimPrefix(f.Message)}）"));
        if (migrated.Count > 0)
            msg += "。已迁：" + string.Join("、", migrated.Select(m => m.DisplayName));
        if (cancelled)
            msg += "。用户取消，未处理的子目录已跳过";
        msg += "。顶层目录仍保留为普通文件夹；已迁走的子目录在原位置为联接。";
        return msg;
    }

    private static string TrimPrefix(string message)
    {
        if (string.IsNullOrEmpty(message)) return "失败";
        const string p1 = "失败并已回滚：";
        const string p2 = "失败且回滚未完成：";
        if (message.StartsWith(p1, StringComparison.Ordinal)) return message[p1.Length..];
        if (message.StartsWith(p2, StringComparison.Ordinal)) return message[p2.Length..];
        return message;
    }
}

/// <summary>枚举到的一个直接子目录快照。</summary>
public sealed record SubfolderEntry(string Path, string Name, bool IsReparse, long Bytes, int DriverFiles, IReadOnlyList<string>? Markers = null);

public sealed record SubfolderCandidate(string Name, string Path, long Bytes);

public sealed record SubfolderSkip(string Name, string Path, string Reason);

/// <summary>源目录改名因拒绝访问失败，并带上当时识别到的占用进程。</summary>
public sealed class RenameAccessDeniedException : StepFailedException
{
    public IReadOnlyList<ProcessRef> Holders { get; }

    public RenameAccessDeniedException(string message, IReadOnlyList<ProcessRef>? holders = null)
        : base(message)
    {
        Holders = holders ?? Array.Empty<ProcessRef>();
    }

    /// <summary>没有占用进程，或全部是受保护、不可结束的进程。</summary>
    public bool AllHoldersUnkillable =>
        Holders.Count == 0 || Holders.All(h => KnownAppProcesses.IsProtectedFromKill(h.Name));
}
