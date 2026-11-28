using System.IO.Enumeration;

namespace CDriveMigrator.Core.Migration;

/// <summary>
/// Chromium / Electron / WebView2 应用（如豆包、飞书、VS Code、微信新版等）"User Data" 中会被持续改写的文件。
/// 它们只要应用（含后台/托盘/WebView2 子进程）还在运行就可能在复制或校验瞬间变化。
/// 仅用于：补拷重试时的日志分类、给出可操作提示、以及 Restart Manager 优先探测锁定。
/// 不会因为文件被判为"可变"就放宽校验——最终仍要求目标与源当前状态一致。
/// </summary>
public static class VolatileFiles
{
    /// <summary>任何位置都视为可变的文件名模式（SQLite WAL/共享内存/回滚日志、锁、单例标记、临时文件）。</summary>
    private static readonly string[] AnywherePatterns =
    {
        "*-wal", "*-shm", "*-journal", "journal*", "*.baj", "LOCK", "lockfile", "Singleton*", "*.tmp", "*.lock",
    };

    /// <summary>仅在 User Data / Cache 类路径下视为可变（LevelDB 日志/清单、Chromium 状态文件、日志）。</summary>
    private static readonly string[] ProfilePatterns =
    {
        "*.log", "LOG", "LOG.old", "CURRENT", "MANIFEST-*", "*.ldb", "Preferences", "Secure Preferences", "Local State",
        "Network Persistent State", "TransportSecurity", "Reporting and NEL", "Trust Tokens", "DIPS", "Cookies",
        "History", "Web Data", "Login Data", "Favicons", "Top Sites", "Visited Links", "Shortcuts", "QuotaManager",
        "index", "data_*", "f_*", "the-real-index",
    };

    /// <summary>Restart Manager 优先注册的"最可能被打开"的文件（锁与数据库）。</summary>
    private static readonly string[] LockProbePatterns =
    {
        "LOCK", "lockfile", "Singleton*", "*-wal", "*-journal", "Cookies", "History", "Web Data", "Login Data",
        "DIPS", "Local State", "*.db", "*.sqlite", "*.ldb", "*.exe", "*.dll",
    };

    public static bool IsChromiumLikePath(string relativePath)
    {
        foreach (var seg in Split(relativePath))
        {
            if (seg.Equals("User Data", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("EBWebView", StringComparison.OrdinalIgnoreCase) ||
                seg.Contains("Cache", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("IndexedDB", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("Local Storage", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("Session Storage", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("Service Worker", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsVolatile(string relativePath)
    {
        var name = FileName(relativePath);
        if (Matches(name, AnywherePatterns)) return true;
        return IsChromiumLikePath(relativePath) && Matches(name, ProfilePatterns);
    }

    public static bool IsLockProbeCandidate(string relativePath) => Matches(FileName(relativePath), LockProbePatterns);

    private static bool Matches(string name, string[] patterns) =>
        patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));

    private static string FileName(string rel)
    {
        var s = rel.Replace('/', '\\');
        var i = s.LastIndexOf('\\');
        return i >= 0 ? s[(i + 1)..] : s;
    }

    private static string[] Split(string rel) => rel.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>根据目录名推测"可能使用该目录的进程名"（Electron 类应用的主进程常与安装目录同名，后台进程可能不在该目录下运行）。</summary>
public static class KnownAppProcesses
{
    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Doubao"] = new[] { "Doubao", "doubao_helper", "DoubaoHelper", "DoubaoUpdate" },
        ["Feishu"] = new[] { "Feishu", "Lark" },
        ["Lark"] = new[] { "Lark", "Feishu" },
        ["DingTalk"] = new[] { "DingTalk", "DingtalkLauncher" },
        ["Tencent"] = new[] { "WeChat", "Weixin", "QQ", "WXWork", "AndrowsSvr", "Androws", "AndrowsAssist", "TxAndroid", "AppMarket" },
        // 应用宝 Android 模拟器：服务进程映像在 D:\Program Files\Tencent\Androws\...，数据在 Roaming\Tencent\Androws
        ["Androws"] = new[] { "AndrowsSvr", "Androws", "AndrowsAssist", "TxAndroid", "AppMarket" },
        ["WeChat"] = new[] { "WeChat", "Weixin", "WeChatAppEx" },
        ["Weixin"] = new[] { "Weixin", "WeChat", "WeChatAppEx" },
        ["Microsoft VS Code"] = new[] { "Code" },
        ["Code"] = new[] { "Code" },
        ["Cursor"] = new[] { "Cursor" },
        ["Discord"] = new[] { "Discord" },
        ["slack"] = new[] { "slack" },
        ["Notion"] = new[] { "Notion" },
        ["Postman"] = new[] { "Postman" },
        ["Obsidian"] = new[] { "Obsidian" },
        ["Kimi"] = new[] { "Kimi" },
        ["Quark"] = new[] { "Quark", "QuarkCloudDrive" },
        ["baidunetdisk"] = new[] { "BaiduNetdisk" },
        // Chrome / Google：映像多在 Program Files，数据在 Local\Google；崩溃处理/更新进程名不以 Chrome 开头
        ["Google"] = new[] { "chrome", "GoogleUpdate", "GoogleCrashHandler", "GoogleCrashHandler64", "software_reporter_tool" },
        ["Chrome"] = new[] { "chrome", "GoogleUpdate", "GoogleCrashHandler", "GoogleCrashHandler64", "software_reporter_tool" },
        // Edge 数据在 Local\Microsoft\Edge（不要把整个 Microsoft 目录做成别名）
        ["Edge"] = new[] { "msedge", "msedgewebview2", "MicrosoftEdgeUpdate", "msedge_proxy", "identity_helper" },
        // WPS / 金山：云服务与宿主进程常从别处启动，且会被服务拉起新 PID
        ["kingsoft"] = ["wps", "wpp", "et", "wpscloudsvr", "wpscenter", "wpsoffice", "promecefpluginhost", "ksolaunch", "ksomisc", "wpspdf", "wpsofficeapp", "qing", "cfgsvr", "wpsupdate"],
        ["Kingsoft"] = ["wps", "wpp", "et", "wpscloudsvr", "wpscenter", "wpsoffice", "promecefpluginhost", "ksolaunch", "ksomisc", "wpspdf", "wpsofficeapp", "qing", "cfgsvr", "wpsupdate"],
        ["WPSOffice"] = ["wps", "wpp", "et", "wpscloudsvr", "wpscenter", "wpsoffice", "promecefpluginhost", "ksolaunch", "ksomisc", "wpspdf", "wpsofficeapp", "qing", "cfgsvr", "wpsupdate"],
        ["wpsoffice"] = ["wps", "wpp", "et", "wpscloudsvr", "wpscenter", "wpsoffice", "promecefpluginhost", "ksolaunch", "ksomisc", "wpspdf", "wpsofficeapp", "qing", "cfgsvr", "wpsupdate"],
        ["WPS Office"] = ["wps", "wpp", "et", "wpscloudsvr", "wpscenter", "wpsoffice", "promecefpluginhost", "ksolaunch", "ksomisc", "wpspdf", "wpsofficeapp", "qing", "cfgsvr", "wpsupdate"],
        ["Kingsoft Office"] = ["wps", "wpp", "et", "wpscloudsvr", "wpscenter", "wpsoffice", "promecefpluginhost", "ksolaunch", "ksomisc", "wpspdf", "wpsofficeapp", "qing", "cfgsvr", "wpsupdate"],
    };

    /// <summary>永不按名称匹配的系统/通用进程。</summary>
    private static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "svchost", "explorer", "csrss", "wininit", "winlogon", "lsass", "services", "smss", "dwm",
        "conhost", "RuntimeBroker", "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost", "MsMpEng",
        "dllhost", "taskhostw", "sihost", "fontdrvhost", "ctfmon", "Update", "Updater", "setup", "cmd", "powershell",
        "pwsh", "robocopy", "CDriveMigrator", "CDriveMigrator.Helper",
    };

    public static IReadOnlyList<string> CandidateNames(string directory)
    {
        var list = new List<string>();
        foreach (var key in RelevantKeys(directory))
        {
            if (Aliases.TryGetValue(key, out var a)) list.AddRange(a);
            if (key.Length >= 4 && !Never.Contains(key)) list.Add(key);
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>进程名是否"像是"该目录对应的应用（精确别名，或以目录名开头且目录名至少 4 个字符）。</summary>
    public static bool IsLikelyAppProcess(string processName, string directory)
    {
        if (string.IsNullOrWhiteSpace(processName) || Never.Contains(processName)) return false;
        foreach (var key in RelevantKeys(directory))
        {
            if (Aliases.TryGetValue(key, out var a) && a.Any(x => AliasMatchesProcess(x, processName)))
                return true;
            if (key.Length >= 4 && !Never.Contains(key) && processName.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>别名精确匹配，或别名长度≥4 时按前缀匹配（AndrowsAssist*、TxAndroid* 等）。</summary>
    internal static bool AliasMatchesProcess(string alias, string processName)
    {
        if (string.IsNullOrEmpty(alias) || string.IsNullOrEmpty(processName)) return false;
        if (alias.Equals(processName, StringComparison.OrdinalIgnoreCase)) return true;
        return alias.Length >= 4 && processName.StartsWith(alias, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>目录叶名，以及路径中出现的已知别名键（如 ...\Roaming\kingsoft\office6 → kingsoft）。</summary>
    internal static IEnumerable<string> RelevantKeys(string directory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var leaf = Paths.WinPath.GetName(directory);
        if (seen.Add(leaf)) yield return leaf;
        var norm = directory.Replace('/', '\\');
        foreach (var key in Aliases.Keys)
        {
            if (norm.Contains("\\" + key + "\\", StringComparison.OrdinalIgnoreCase) ||
                norm.EndsWith("\\" + key, StringComparison.OrdinalIgnoreCase))
            {
                if (seen.Add(key)) yield return key;
            }
        }
    }

    /// <summary>关键系统进程：连礼貌关闭也不尝试。</summary>
    private static readonly HashSet<string> CriticalSystem = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "csrss", "wininit", "winlogon", "lsass", "services", "smss", "svchost",
    };

    /// <summary>禁止 Kill（含整树）的进程：关键系统 + explorer + Defender 等。</summary>
    private static readonly HashSet<string> NoKill = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "csrss", "wininit", "winlogon", "lsass", "services", "smss", "svchost",
        "explorer", "MsMpEng", "NisSrv", "SecurityHealthService", "Sense", "MpCmdRun",
        "CDriveMigrator", "CDriveMigrator.Helper",
    };

    public static bool IsCriticalSystemProcess(string processName) =>
        !string.IsNullOrWhiteSpace(processName) && CriticalSystem.Contains(processName);

    /// <summary>即使勾选强制结束也不 Kill（可对 explorer 礼貌 CloseMainWindow）。</summary>
    public static bool IsProtectedFromKill(string processName) =>
        !string.IsNullOrWhiteSpace(processName) && NoKill.Contains(processName);
}

/// <summary>
/// 按目录关联的 Windows 服务名/显示名模式（用于迁移前临时 Stop、结束后再 Start；不改启动类型）。
/// 用子串匹配枚举到的服务，避免写死单一服务名（WPS 各版本服务名可能不同）。
/// </summary>
public static class KnownAppServices
{
    private static readonly HashSet<string> WpsKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "kingsoft", "Kingsoft", "WPSOffice", "wpsoffice", "WPS Office", "Kingsoft Office",
    };

    private static readonly string[] AndrowsNamePatterns = { "androws", "txandroid", "appmarket" };
    private static readonly string[] AndrowsImageFragments = { @"\Tencent\Androws\" };

    private static readonly Dictionary<string, string[]> Patterns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tencent"] = AndrowsNamePatterns,
        ["Androws"] = AndrowsNamePatterns,
        ["kingsoft"] = new[] { "wps", "kingsoft", "ksolaunch", "wpscloud", "wpsoffice", "ksomisc", "promecef" },
        ["Kingsoft"] = new[] { "wps", "kingsoft", "ksolaunch", "wpscloud", "wpsoffice", "ksomisc", "promecef" },
        ["WPSOffice"] = new[] { "wps", "kingsoft", "ksolaunch", "wpscloud", "wpsoffice", "ksomisc", "promecef" },
        ["wpsoffice"] = new[] { "wps", "kingsoft", "ksolaunch", "wpscloud", "wpsoffice", "ksomisc", "promecef" },
        ["WPS Office"] = new[] { "wps", "kingsoft", "ksolaunch", "wpscloud", "wpsoffice", "ksomisc", "promecef" },
        ["Kingsoft Office"] = new[] { "wps", "kingsoft", "ksolaunch", "wpscloud", "wpsoffice", "ksomisc", "promecef" },
    };

    public static bool LooksLikeWpsFamily(string directory) =>
        KnownAppProcesses.RelevantKeys(directory).Any(k => WpsKeys.Contains(k));

    /// <summary>与该目录相关、应按映像路径关联的服务（例如映像位于 \Tencent\Androws\ 下的应用宝模拟器服务）。</summary>
    public static IReadOnlyList<string> ImagePathFragmentsFor(string directory)
    {
        var list = new List<string>();
        foreach (var key in KnownAppProcesses.RelevantKeys(directory))
        {
            if (key.Equals("Tencent", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Androws", StringComparison.OrdinalIgnoreCase))
                list.AddRange(AndrowsImageFragments);
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<string> PatternsFor(string directory)
    {
        var list = new List<string>();
        foreach (var key in KnownAppProcesses.RelevantKeys(directory))
            if (Patterns.TryGetValue(key, out var p)) list.AddRange(p);
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool Matches(string serviceName, string displayName, IReadOnlyList<string> patterns) =>
        Matches(serviceName, displayName, patterns, imagePath: null, imageFragments: null);

    public static bool Matches(string serviceName, string displayName, IReadOnlyList<string> patterns,
        string? imagePath, IReadOnlyList<string>? imageFragments)
    {
        foreach (var pat in patterns)
        {
            if (serviceName.Contains(pat, StringComparison.OrdinalIgnoreCase)) return true;
            if (displayName.Contains(pat, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (imageFragments is { Count: > 0 } && !string.IsNullOrEmpty(imagePath))
        {
            foreach (var frag in imageFragments)
            {
                if (frag.Length > 0 && imagePath.Contains(frag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }
}
