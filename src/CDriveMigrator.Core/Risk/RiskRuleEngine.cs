using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Risk;

/// <summary>
/// 路径 + 内容特征 + 服务表 → 风险等级。
/// 规则分两步：
/// 1) 位置基线（取最具体的一条）：保护目录→不迁；已知缓存→低；PF/ProgramData→高；AppData→中……
/// 2) 风险升级（取最大值）：服务/驱动/安全软件/反作弊/内部联接/系统组件/不可读条目。
/// 不访问文件系统，可在任何平台上测试。
/// </summary>
public sealed class RiskRuleEngine
{
    private readonly KnownRoots _roots;
    private readonly IServiceCatalog _services;

    public RiskRuleEngine(KnownRoots roots, IServiceCatalog? services = null)
    {
        _roots = roots;
        _services = services ?? EmptyServiceCatalog.Instance;
    }

    public KnownRoots Roots => _roots;

    public RiskAssessment Assess(string path, DirectoryStats? stats = null, InstalledProgramInfo? program = null, bool isReparsePoint = false)
    {
        var acc = new Accumulator();
        stats ??= DirectoryStats.Empty;

        if (string.IsNullOrWhiteSpace(path) || !WinPath.IsFullyQualified(path))
        {
            acc.Raise(RiskLevel.DoNotMigrate, "R-PATH-INVALID", "路径为空或不是完整的本地盘符路径");
            return acc.Build();
        }

        var p = WinPath.Normalize(path);
        ClassifyLocation(p, acc);
        ApplyEscalations(p, stats, program, isReparsePoint, acc);
        return acc.Build();
    }

    // ---------------- 位置基线 ----------------

    private void ClassifyLocation(string p, Accumulator acc)
    {
        var sysDrive = _roots.SystemDrive;
        if (!WinPath.IsSameOrUnder(p, sysDrive))
        {
            acc.Base(RiskLevel.DoNotMigrate, "R-NOT-SYSTEM-DRIVE", "不在系统盘上，无需迁移");
            return;
        }

        // 关键根目录本身
        var protectedRoots = new[]
        {
            sysDrive, _roots.WindowsDir, _roots.ProgramFiles, _roots.ProgramFilesX86, _roots.ProgramData,
            _roots.UsersRoot, _roots.UserProfile, _roots.LocalAppData, _roots.RoamingAppData, _roots.LocalLow,
            WinPath.Combine(_roots.UserProfile, "AppData"),
        };
        if (protectedRoots.Any(r => WinPath.EqualsPath(p, r)))
        {
            acc.Base(RiskLevel.DoNotMigrate, "R-KNOWN-ROOT", "系统关键根目录本身，不能整体迁移");
            return;
        }
        if (_roots.TempDir is { } temp && WinPath.IsSameOrUnder(p, temp))
        {
            acc.Base(RiskLevel.DoNotMigrate, "R-TEMP", "临时目录请使用\"缓存清理\"，不要迁移");
            return;
        }

        if (WinPath.IsSameOrUnder(p, _roots.WindowsDir))
        {
            acc.Base(RiskLevel.DoNotMigrate, "R-WINDOWS", "Windows 系统目录（含 WinSxS 等），禁止迁移");
            return;
        }

        // 盘符根下的系统目录
        var rootSegs = WinPath.RelativeSegments(p, sysDrive);
        if (rootSegs.Count > 0 && RiskKeywords.DriveRootSystem.Any(n => n.Equals(rootSegs[0], StringComparison.OrdinalIgnoreCase)))
        {
            acc.Base(RiskLevel.DoNotMigrate, "R-DRIVE-ROOT-SYSTEM", $"系统盘根目录下的系统/厂商目录 \"{rootSegs[0]}\"");
            return;
        }

        // Program Files / (x86)
        foreach (var pf in new[] { _roots.ProgramFiles, _roots.ProgramFilesX86 })
        {
            if (!WinPath.IsStrictlyUnder(p, pf)) continue;
            var segs = WinPath.RelativeSegments(p, pf);
            var first = segs[0];
            if (first.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase) || first.Equals("ModifiableWindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-STORE-APP", "Microsoft Store/MSIX 应用目录，受系统保护",
                    new OfficialMoveHint(OfficialMoveKind.StoreAppMove, "请使用 设置 > 应用 > 已安装的应用 > 选择应用 > 移动，将商店应用移到其他盘。", "ms-settings:appsfeatures"));
                return;
            }
            if (RiskKeywords.ProgramFilesSystem.Any(n => n.Equals(first, StringComparison.OrdinalIgnoreCase)))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-PF-SYSTEM", $"Program Files 下的系统组件 \"{first}\"");
                return;
            }
            if (RiskKeywords.SegmentMatches(first, RiskKeywords.DriverVendors))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-DRIVER-VENDOR", $"硬件/驱动/虚拟化厂商目录 \"{first}\"，通常含驱动与服务");
                return;
            }
            if (segs.Count > 2)
            {
                acc.Base(RiskLevel.High, "R-PF-DEEP", "Program Files 中的子目录：建议迁移整个程序目录而非其中一部分");
                return;
            }
            acc.Base(RiskLevel.High, "R-PF", "Program Files 下的已安装程序：联接对大多数程序透明，但更新/修复程序可能受影响");
            if (first.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))
                acc.Note("R-PF-MICROSOFT", "微软产品（Office/VS/SQL 等）常带服务与修复机制，请格外谨慎");
            return;
        }

        // ProgramData
        if (WinPath.IsStrictlyUnder(p, _roots.ProgramData))
        {
            var segs = WinPath.RelativeSegments(p, _roots.ProgramData);
            if (RiskKeywords.ProgramDataSystem.Any(n => n.Equals(segs[0], StringComparison.OrdinalIgnoreCase)))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-PD-SYSTEM", $"ProgramData 下的系统/安装缓存目录 \"{segs[0]}\"");
                return;
            }
            if (RiskKeywords.SegmentMatches(segs[0], RiskKeywords.DriverVendors))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-DRIVER-VENDOR", $"硬件/驱动厂商数据目录 \"{segs[0]}\"");
                return;
            }
            acc.Base(RiskLevel.High, "R-PD", "ProgramData 为全机共享数据，常被服务使用");
            return;
        }

        // 用户目录
        if (WinPath.IsStrictlyUnder(p, _roots.UsersRoot) && !WinPath.IsSameOrUnder(p, _roots.UserProfile))
        {
            var segs = WinPath.RelativeSegments(p, _roots.UsersRoot);
            if (segs[0].Equals("Default", StringComparison.OrdinalIgnoreCase) || segs[0].Equals("Public", StringComparison.OrdinalIgnoreCase)
                || segs[0].Equals("All Users", StringComparison.OrdinalIgnoreCase) || segs[0].Equals("Default User", StringComparison.OrdinalIgnoreCase))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-USERS-SPECIAL", "系统默认/公共用户目录");
                return;
            }
            acc.Base(RiskLevel.DoNotMigrate, "R-OTHER-USER", "其他用户的目录，MVP 只处理当前用户");
            return;
        }

        if (WinPath.IsStrictlyUnder(p, _roots.UserProfile))
        {
            ClassifyUserProfile(p, acc);
            return;
        }

        acc.Base(RiskLevel.High, "R-OTHER", "系统盘上的其他目录，用途不明");
    }

    private void ClassifyUserProfile(string p, Accumulator acc)
    {
        var chromeCache = ChromeCachePaths.Identify(p, _roots);
        if (chromeCache.HasValue)
        {
            var label = chromeCache == ChromeCacheKind.Website ? "Chrome 网站缓存（可能包含离线内容）" : "Chrome 网页缓存";
            acc.Base(RiskLevel.Medium, "R-CHROME-CACHE", $"{label}：完全退出 Chrome 和 Chrome 网页应用后，单独确认迁移");
            return;
        }

        // 已知低风险缓存（最具体，先判断）
        foreach (var (baseName, cacheRel, label) in RiskKeywords.LowRiskCaches)
        {
            var baseDir = baseName switch
            {
                "local" => _roots.LocalAppData,
                "roaming" => _roots.RoamingAppData,
                _ => _roots.UserProfile,
            };
            var cacheRoot = WinPath.Combine(baseDir, cacheRel);
            if (WinPath.IsSameOrUnder(p, cacheRoot))
            {
                acc.Base(RiskLevel.Low, "R-CACHE", $"{label}：可重建/可再下载的数据");
                return;
            }
        }

        // LocalAppData
        if (WinPath.IsStrictlyUnder(p, _roots.LocalAppData))
        {
            var segs = WinPath.RelativeSegments(p, _roots.LocalAppData);
            var first = segs[0];
            if (first.Equals("Packages", StringComparison.OrdinalIgnoreCase) || first.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) && segs.Count >= 2 && segs[1].Equals("WindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-STORE-APP-DATA", "商店应用数据目录（Packages/WindowsApps），由系统管理",
                    new OfficialMoveHint(OfficialMoveKind.StoreAppMove, "请使用 设置 > 应用 > 已安装的应用 > 移动。", "ms-settings:appsfeatures"));
                return;
            }
            if (first.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                // Local\Microsoft 下大多是系统/Edge/Office 数据
                acc.Base(RiskLevel.DoNotMigrate, "R-LOCAL-MICROSOFT", "LocalAppData\\Microsoft 下为 Windows/Office/Edge 等系统数据");
                return;
            }
            if (first.Equals("Temp", StringComparison.OrdinalIgnoreCase))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-TEMP", "临时目录请使用\"缓存清理\"");
                return;
            }
            if (first.Equals("Programs", StringComparison.OrdinalIgnoreCase))
            {
                if (segs.Count == 1)
                {
                    acc.Base(RiskLevel.DoNotMigrate, "R-KNOWN-ROOT", "用户级程序根目录本身，请选择其中的单个程序");
                    return;
                }
                acc.Base(RiskLevel.Medium, "R-LOCAL-PROGRAM", "用户级安装的程序：需关闭程序后迁移，自动更新器通常兼容联接");
                return;
            }
            if (segs.Count == 1 && (first.EndsWith("Cache", StringComparison.OrdinalIgnoreCase) || first.EndsWith("Caches", StringComparison.OrdinalIgnoreCase)))
            {
                acc.Base(RiskLevel.Low, "R-CACHE-NAME", "名称表明是缓存目录");
                return;
            }
            acc.Base(RiskLevel.Medium, "R-LOCAL", "应用本地数据：需关闭对应程序后迁移");
            return;
        }

        // Roaming
        if (WinPath.IsStrictlyUnder(p, _roots.RoamingAppData))
        {
            var segs = WinPath.RelativeSegments(p, _roots.RoamingAppData);
            if (segs[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-ROAMING-MICROSOFT", "Roaming\\Microsoft 包含开始菜单、凭据、证书等系统数据");
                return;
            }
            acc.Base(RiskLevel.Medium, "R-ROAMING", "应用漫游配置/数据：需关闭对应程序后迁移；域漫游配置文件环境不建议");
            return;
        }

        if (WinPath.IsSameOrUnder(p, _roots.LocalLow))
        {
            acc.Base(RiskLevel.Medium, "R-LOCALLOW", "LocalLow 应用数据（多为游戏/浏览器插件）");
            return;
        }

        var rel = WinPath.RelativeSegments(p, _roots.UserProfile);
        if (rel[0].Equals("AppData", StringComparison.OrdinalIgnoreCase))
        {
            acc.Base(RiskLevel.DoNotMigrate, "R-APPDATA-OTHER", "AppData 下未知位置");
            return;
        }
        if (RiskKeywords.UserKnownFolders.Any(k => k.Equals(rel[0], StringComparison.OrdinalIgnoreCase)))
        {
            if (rel.Count == 1)
            {
                acc.Base(RiskLevel.DoNotMigrate, "R-KNOWN-FOLDER", $"用户库文件夹 \"{rel[0]}\" 请使用 Windows 官方的\"位置\"选项卡迁移",
                    new OfficialMoveHint(OfficialMoveKind.KnownFolderLocation, $"右键 {rel[0]} > 属性 > 位置 > 移动，选择其他盘上的文件夹。"));
                return;
            }
            var name = rel[^1];
            if (rel.Count >= 2 && (rel[1].Equals("WeChat Files", StringComparison.OrdinalIgnoreCase) || rel[1].Equals("Tencent Files", StringComparison.OrdinalIgnoreCase) || rel[1].Equals("xwechat_files", StringComparison.OrdinalIgnoreCase)))
            {
                acc.Base(RiskLevel.Medium, "R-CHAT-FILES", "聊天软件文件目录：优先使用软件自带的\"存储位置\"设置；联接迁移前须完全退出该软件",
                    new OfficialMoveHint(OfficialMoveKind.AppBuiltInSetting, "微信/QQ：设置 > 文件管理 > 更改存储位置。"));
                return;
            }
            acc.Base(RiskLevel.Medium, "R-KNOWN-FOLDER-CHILD", $"用户库文件夹中的子目录 \"{name}\"");
            return;
        }
        if (rel[0].StartsWith('.'))
        {
            acc.Base(RiskLevel.Medium, "R-DOTFOLDER", "用户目录下的工具配置/数据目录");
            return;
        }
        acc.Base(RiskLevel.Medium, "R-PROFILE", "用户目录下的其他文件夹");
    }

    // ---------------- 风险升级 ----------------

    private void ApplyEscalations(string p, DirectoryStats stats, InstalledProgramInfo? program, bool isReparsePoint, Accumulator acc)
    {
        var segments = WinPath.RelativeSegments(p, _roots.SystemDrive);

        if (isReparsePoint)
            acc.Raise(RiskLevel.DoNotMigrate, "R-IS-REPARSE", "该目录本身已是联接/符号链接（可能已迁移过）");

        if (stats.InnerReparsePoints > 0)
            acc.Raise(RiskLevel.DoNotMigrate, "R-INNER-REPARSE", $"目录内部含 {stats.InnerReparsePoints} 个联接/符号链接，自动复制可能丢失链接结构");

        if (RiskKeywords.FirstMatch(segments, RiskKeywords.SecurityVendors) is { } sec)
            acc.Raise(RiskLevel.DoNotMigrate, "R-SECURITY", $"安全软件目录（{sec}）：含驱动与自保护，禁止迁移");

        if (RiskKeywords.FirstMatch(segments, RiskKeywords.AntiCheat) is { } ac)
            acc.Raise(RiskLevel.DoNotMigrate, "R-ANTICHEAT", $"反作弊组件（{ac}）：通常含内核驱动/服务，禁止迁移");
        else if (stats.Markers.Count > 0)
            acc.Raise(RiskLevel.DoNotMigrate, "R-ANTICHEAT-MARKER", $"目录中发现反作弊组件（{string.Join(", ", stats.Markers.Take(3))}），禁止自动迁移");

        if (stats.DriverFiles > 0)
            acc.Raise(RiskLevel.DoNotMigrate, "R-DRIVER-FILES", $"包含 {stats.DriverFiles} 个驱动文件（.sys）");

        var hits = _services.GetServices()
            .Select(s => (s, exe: ServiceImagePathParser.ExtractExecutable(s.ImagePath, _roots.WindowsDir)))
            .Where(t => t.exe != null && WinPath.IsSameOrUnder(t.exe, p))
            .Select(t => t.s)
            .ToList();
        if (hits.Count > 0)
        {
            var kind = hits.Any(h => h.IsDriver) ? "驱动/服务" : "Windows 服务";
            acc.Raise(RiskLevel.DoNotMigrate, "R-SERVICE", $"注册了 {kind}：{string.Join(", ", hits.Take(3).Select(h => h.Name))}");
        }

        if (program is not null)
        {
            if (program.IsSystemComponent)
                acc.Raise(RiskLevel.DoNotMigrate, "R-SYSTEM-COMPONENT", "注册表标记为系统组件（SystemComponent=1）");
            if (program.IsWindowsInstaller)
                acc.Raise(RiskLevel.High, "R-MSI", "MSI 安装：修复/升级时 Windows Installer 会按原路径校验");
            if (program.Publisher is { } pub && RiskKeywords.SegmentMatches(pub, RiskKeywords.SecurityVendors))
                acc.Raise(RiskLevel.DoNotMigrate, "R-SECURITY-PUBLISHER", $"发布者为安全软件厂商（{pub}）");
        }

        if (stats.InaccessibleEntries > 0)
            acc.Raise(RiskLevel.Medium, "R-INACCESSIBLE", $"{stats.InaccessibleEntries} 个条目无权限读取，统计可能不完整（迁移时由管理员 Helper 复制）");

        if (stats.Truncated)
            acc.Note("R-TRUNCATED", "扫描达到上限被截断，大小为估计值");
    }

    private sealed class Accumulator
    {
        private RiskLevel _level = RiskLevel.Low;
        private bool _hasBase;
        private readonly List<string> _reasons = new();
        private readonly List<string> _ids = new();
        private OfficialMoveHint? _hint;

        public void Base(RiskLevel level, string id, string reason, OfficialMoveHint? hint = null)
        {
            _hasBase = true;
            if (level > _level) _level = level;
            _ids.Add(id);
            _reasons.Add(reason);
            _hint ??= hint;
        }

        public void Raise(RiskLevel level, string id, string reason)
        {
            if (level > _level) _level = level;
            _ids.Add(id);
            _reasons.Add(reason);
        }

        public void Note(string id, string reason)
        {
            _ids.Add(id);
            _reasons.Add(reason);
        }

        public RiskAssessment Build() => new()
        {
            Level = _hasBase || _ids.Count > 0 ? _level : RiskLevel.High,
            Reasons = _reasons.ToArray(),
            RuleIds = _ids.ToArray(),
            OfficialHint = _hint,
        };
    }
}
