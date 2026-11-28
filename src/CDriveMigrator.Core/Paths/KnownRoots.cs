namespace CDriveMigrator.Core.Paths;

/// <summary>
/// 当前环境的关键目录。生产环境由 <see cref="FromEnvironment"/> 生成；单元测试可手工构造。
/// </summary>
public sealed record KnownRoots
{
    public required string SystemDrive { get; init; }      // C:\
    public required string WindowsDir { get; init; }       // C:\Windows
    public required string ProgramFiles { get; init; }     // C:\Program Files
    public required string ProgramFilesX86 { get; init; }  // C:\Program Files (x86)
    public required string ProgramData { get; init; }      // C:\ProgramData
    public required string UsersRoot { get; init; }        // C:\Users
    public required string UserProfile { get; init; }      // C:\Users\me
    public required string LocalAppData { get; init; }     // C:\Users\me\AppData\Local
    public required string RoamingAppData { get; init; }   // C:\Users\me\AppData\Roaming
    public string? TempDir { get; init; }

    public string LocalLow => WinPath.Combine(WinPath.Normalize(LocalAppData), "..", "LocalLow");

    public static KnownRoots ForUser(string userName, string drive = "C:") => new()
    {
        SystemDrive = drive + "\\",
        WindowsDir = drive + @"\Windows",
        ProgramFiles = drive + @"\Program Files",
        ProgramFilesX86 = drive + @"\Program Files (x86)",
        ProgramData = drive + @"\ProgramData",
        UsersRoot = drive + @"\Users",
        UserProfile = drive + @"\Users\" + userName,
        LocalAppData = drive + @"\Users\" + userName + @"\AppData\Local",
        RoamingAppData = drive + @"\Users\" + userName + @"\AppData\Roaming",
        TempDir = drive + @"\Users\" + userName + @"\AppData\Local\Temp",
    };

    public static KnownRoots FromEnvironment()
    {
        string Env(Environment.SpecialFolder f, string fallback)
        {
            var v = Environment.GetFolderPath(f);
            return string.IsNullOrEmpty(v) ? fallback : v;
        }
        var win = Env(Environment.SpecialFolder.Windows, @"C:\Windows");
        var sysDrive = WinPath.GetDriveRoot(win) ?? @"C:\";
        var profile = Env(Environment.SpecialFolder.UserProfile, sysDrive + @"Users\Default");
        return new KnownRoots
        {
            SystemDrive = sysDrive,
            WindowsDir = WinPath.Normalize(win),
            ProgramFiles = WinPath.Normalize(Env(Environment.SpecialFolder.ProgramFiles, sysDrive + "Program Files")),
            ProgramFilesX86 = WinPath.Normalize(Env(Environment.SpecialFolder.ProgramFilesX86, sysDrive + "Program Files (x86)")),
            ProgramData = WinPath.Normalize(Env(Environment.SpecialFolder.CommonApplicationData, sysDrive + "ProgramData")),
            UsersRoot = WinPath.Normalize(WinPath.Combine(profile, "..")),
            UserProfile = WinPath.Normalize(profile),
            LocalAppData = WinPath.Normalize(Env(Environment.SpecialFolder.LocalApplicationData, profile + @"\AppData\Local")),
            RoamingAppData = WinPath.Normalize(Env(Environment.SpecialFolder.ApplicationData, profile + @"\AppData\Roaming")),
            TempDir = WinPath.Normalize(Path.GetTempPath()),
        };
    }
}
