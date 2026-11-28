namespace CDriveMigrator.Core.Risk;

/// <summary>风险规则使用的关键字表。按"路径段"匹配（段等于或以关键字开头），大小写不敏感。</summary>
public static class RiskKeywords
{
    /// <summary>安全软件（杀毒/EDR/主机防护）。这类软件带驱动与自保护，绝不迁移。</summary>
    public static readonly string[] SecurityVendors =
    {
        "Windows Defender", "Windows Defender Advanced Threat Protection", "Windows Security",
        "Kaspersky", "Kaspersky Lab", "Norton", "NortonLifeLock", "Norton Security", "McAfee", "Symantec",
        "ESET", "Avast Software", "Avast", "AVG", "Avira", "Bitdefender", "Sophos", "Trend Micro",
        "Malwarebytes", "Panda Security", "F-Secure", "COMODO", "Webroot", "G DATA", "Emsisoft",
        "ZoneAlarm", "CheckPoint", "Quick Heal", "K7 Computing", "CrowdStrike", "SentinelOne", "Cylance",
        "Carbon Black", "Cisco Secure", "Huorong", "火绒", "360", "360Safe", "360安全卫士", "360sd",
        "QQPCMgr", "腾讯电脑管家", "Tencent PC Manager", "KSafe", "kingsoft antivirus", "金山毒霸", "Rising", "瑞星",
    };

    /// <summary>反作弊组件（通常带内核驱动/服务）。</summary>
    public static readonly string[] AntiCheat =
    {
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BattlEye", "BEService", "Riot Vanguard", "Vanguard",
        "AntiCheatExpert", "ACE-BASE", "nProtect", "GameGuard", "XIGNCODE", "XIGNCODE3", "FACEIT", "FACEIT AC",
        "Wellbia", "ESEA", "mhyprot", "PunkBuster", "Ricochet", "TP3Helper", "TenProtect",
    };

    /// <summary>硬件/驱动套件厂商目录（位于 Program Files / ProgramData 时视为驱动相关）。</summary>
    public static readonly string[] DriverVendors =
    {
        "NVIDIA Corporation", "NVIDIA", "Intel", "Intel Corporation", "AMD", "ATI Technologies", "Realtek",
        "Synaptics", "Dolby", "Waves", "ELAN", "Conexant", "IDT", "Killer Networking", "Rivet Networks",
        "VMware", "Oracle VirtualBox", "VirtualBox", "Hyper-V", "WSL",
    };

    /// <summary>Program Files 下的系统组件目录名。</summary>
    public static readonly string[] ProgramFilesSystem =
    {
        "WindowsApps", "ModifiableWindowsApps", "Windows Defender", "Windows Defender Advanced Threat Protection",
        "Windows Security", "Windows NT", "Windows Mail", "Windows Media Player", "Windows Photo Viewer",
        "Windows Portable Devices", "Windows Sidebar", "WindowsPowerShell", "Windows Multimedia Platform",
        "Common Files", "Internet Explorer", "Microsoft Update Health Tools", "Reference Assemblies",
        "dotnet", "MSBuild", "Uninstall Information", "Microsoft.NET", "Windows Kits", "PowerShell",
        "WSL", "Hyper-V", "Windows Identity Foundation", "Microsoft Analysis Services",
    };

    /// <summary>ProgramData 下禁止迁移的目录。</summary>
    public static readonly string[] ProgramDataSystem =
    {
        "Microsoft", "Package Cache", "Packages", "regid.1991-06.com.microsoft", "ssh", "USOPrivate", "USOShared",
        "SoftwareDistribution", "Windows App Certification Kit", "Microsoft OneDrive", "chocolatey",
    };

    /// <summary>系统盘根目录下的系统/隐藏目录。</summary>
    public static readonly string[] DriveRootSystem =
    {
        "Windows", "Boot", "Recovery", "System Volume Information", "$Recycle.Bin", "$WinREAgent",
        "$Windows.~BT", "$Windows.~WS", "Windows.old", "PerfLogs", "Config.Msi", "Documents and Settings",
        "MSOCache", "OneDriveTemp", "inetpub", "Intel", "AMD", "NVIDIA", "Drivers", "ESD",
    };

    /// <summary>用户库文件夹：应使用 Windows 官方"位置"选项卡迁移，而不是联接。</summary>
    public static readonly string[] UserKnownFolders =
    {
        "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "Favorites", "Contacts",
        "Links", "Saved Games", "Searches", "3D Objects", "OneDrive",
    };

    /// <summary>可重建缓存的相对路径模式（相对用户目录或 LocalAppData/Roaming），命中即低风险。</summary>
    public static readonly (string Base, string Relative, string Label)[] LowRiskCaches =
    {
        ("profile", @".nuget\packages", "NuGet 包缓存"),
        ("profile", @".gradle", "Gradle 缓存"),
        ("profile", @".m2", "Maven 本地仓库"),
        ("profile", @".cargo\registry", "Cargo 注册表缓存"),
        ("profile", @".rustup\toolchains", "Rust 工具链"),
        ("profile", @"go\pkg\mod", "Go 模块缓存"),
        ("profile", @".cache", "通用缓存目录"),
        ("profile", @".vscode\extensions", "VS Code 扩展"),
        ("profile", @".android\avd", "Android 模拟器镜像"),
        ("profile", @"scoop\cache", "Scoop 下载缓存"),
        ("profile", @".conda\pkgs", "Conda 包缓存"),
        ("profile", @"anaconda3\pkgs", "Anaconda 包缓存"),
        ("profile", @"miniconda3\pkgs", "Miniconda 包缓存"),
        ("local", @"npm-cache", "npm 缓存"),
        ("roaming", @"npm-cache", "npm 缓存"),
        ("local", @"pip\Cache", "pip 缓存"),
        ("local", @"Yarn\Cache", "Yarn 缓存"),
        ("local", @"pnpm\store", "pnpm 存储"),
        ("local", @"pnpm-store", "pnpm 存储"),
        ("local", @"NuGet\v3-cache", "NuGet HTTP 缓存"),
        ("local", @"JetBrains", "JetBrains 缓存/索引"),
        ("local", @"Android\Sdk", "Android SDK"),
        ("local", @"Temp\chocolatey", "Chocolatey 缓存"),
        ("local", @"go-build", "Go 构建缓存"),
        ("local", @"ms-playwright", "Playwright 浏览器"),
        ("local", @"Unity\cache", "Unity 缓存"),
    };

    public static bool SegmentMatches(string segment, IEnumerable<string> keywords) =>
        keywords.Any(k => segment.Equals(k, StringComparison.OrdinalIgnoreCase)
                          || (k.Length >= 3 && segment.StartsWith(k + " ", StringComparison.OrdinalIgnoreCase))
                          || (k.Length >= 5 && segment.StartsWith(k, StringComparison.OrdinalIgnoreCase)));

    public static string? FirstMatch(IEnumerable<string> segments, IEnumerable<string> keywords)
    {
        var list = keywords as string[] ?? keywords.ToArray();
        foreach (var s in segments)
            if (SegmentMatches(s, list)) return s;
        return null;
    }

    /// <summary>扫描时用于收集 Markers 的名称集合（目录/文件名）。</summary>
    public static bool IsMarkerName(string name) =>
        SegmentMatches(name, AntiCheat) ||
        name.Equals("BEService.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("EasyAntiCheat_Setup.exe", StringComparison.OrdinalIgnoreCase);
}
