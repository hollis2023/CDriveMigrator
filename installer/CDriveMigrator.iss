; Inno Setup 6 脚本：打包"自包含"发布目录（内含 .NET 8 + WPF 运行时），
; 不依赖、也不检测目标机上的 .NET Desktop Runtime —— 安装后即可独立运行。
;
; 推荐：.\build\build.ps1 -Installer            （x64）
;       .\build\build.ps1 -Runtime win-arm64 -Installer   （ARM64）
; 手动：ISCC.exe /DArch=x64 installer\CDriveMigrator.iss   （需先有 out\win-x64\app）
;
; 签名：在 Inno Setup > Tools > Configure Sign Tools 中添加名为 signtool 的工具
;      （如 "C:\...\signtool.exe" sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /sha1 <指纹> $f），
;      然后取消下方 SignTool / SignedUninstaller 两行注释，安装包与卸载程序都会被签名。

#ifndef Arch
  #define Arch "x64"
#endif
#ifndef AppVersion
  #define AppVersion "0.1.12"
#endif
#define AppName "C盘迁移助手"
#define AppPublisher "CDriveMigrator Project"
#define AppExe "CDriveMigrator.exe"
#if Arch == "arm64"
  #define Rid "win-arm64"
  #define ArchAllowed "arm64"
#else
  #define Rid "win-x64"
  #define ArchAllowed "x64compatible"
#endif
#define SourceDir "..\out\" + Rid + "\app"

#if !FileExists(SourceDir + "\CDriveMigrator.exe") || !FileExists(SourceDir + "\CDriveMigrator.Helper.exe")
  #error 未找到发布目录，请先运行 build\build.ps1
#endif
#if !FileExists(SourceDir + "\hostfxr.dll") || !FileExists(SourceDir + "\coreclr.dll")
  #error 发布目录不是自包含形态（缺少 .NET 运行时文件），请不要用 -FrameworkDependent 构建安装包
#endif

[Setup]
AppId={{6C1C5E7B-3A0B-4C59-9E0E-2D7C4B1F0A01}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} 安装程序
DefaultDirName={autopf}\CDriveMigrator
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchAllowed}
MinVersion=10.0.17763
OutputDir=..\out\installer
OutputBaseFilename=CDriveMigrator-Setup-{#AppVersion}-{#Rid}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\src\CDriveMigrator\Assets\app.ico
; SignTool=signtool
; SignedUninstaller=yes

[Languages]
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Files]
; 整个自包含目录（主程序、Helper、.NET 运行时）原样安装到同一目录
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; Flags: unchecked

[Run]
Filename: "{app}\{#AppExe}"; Description: "启动 {#AppName}"; Flags: nowait postinstall skipifsilent unchecked

; 不安装 .NET 运行时、不安装 VC++ 运行库或任何第三方组件；不注册服务、不加开机自启、不创建计划任务。
; 卸载不会删除 %LOCALAPPDATA%\CDriveMigrator（其中的迁移记录用于将来还原），也不会撤销已完成的迁移。
