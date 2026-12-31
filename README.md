# C盘迁移助手（CDriveMigrator）v0.1.14 MVP

Windows 桌面端（WPF）本机工具：**扫描** C 盘大目录与已安装程序并标注风险 → 用**目录联接（junction）安全迁移**到其他盘 → **安全缓存清理**。
所有操作都在用户自己的 Windows 电脑上、在 GUI 中由用户确认后执行；没有后端服务，不联网。

> **免装 .NET、无需其他插件依赖即可运行**：默认发布为 *自包含（self-contained）* 包，.NET 8 与 WPF 运行时随程序一起分发。
> 用户拿到安装包或便携 zip 后，**不需要**安装 .NET Desktop Runtime、VC++ 运行库或任何其他组件，Windows 10 1809+ / Windows 11 上直接运行。代价是体积更大（约 150–160 MB 解压后，zip 约 62 MB）。

> **状态说明（请务必阅读）**
> - v0.1.10 在 Windows 上通过了 387 项 Core 单元测试，包含 Chrome 缓存识别、单项确认以及拒绝从已联接的上级目录继续迁移。
> - 新增的 Chrome 缓存在 Windows 界面中的实际迁移与还原仍待验收。首次验证可在测试环境使用可重建的缓存目录。

---

## 1. 功能清单（MVP 已实现）

### CPU 与内存

「一键释放资源」会自动测量并直接请求关闭支持的应用窗口。请先保存工作并结束通话、传输。

若要为虚拟机释放资源，打开「CPU 与内存」，点「测量当前占用」。点击「一键勾选可关闭应用」，按需取消勾选。保存工作后点击「关闭所选应用」，核对列表并确认。页面会显示发送关闭请求的数量、退出情况，以及操作前后的可用物理内存和整机 CPU。私有提交内存用于比较占用，释放量以实际物理内存变化为准。

### Chrome 缓存迁移

如果 Chrome 的用户数据目录或上级目录已改为联接，扫描页会显示跳过原因和联接目标。可在「已迁移 / 还原」查看本工具的迁移记录。

在「扫描」中勾选 AppData。默认配置和编号配置中的「Chrome 网页缓存」及「Chrome 网站缓存（Service Worker）」会按当前大小阈值单独列出。需要查看较小项目时可调低阈值。

正常退出 Chrome 和用 Chrome 打开的网页应用后，选择具体缓存目录，按中风险项目逐个确认。程序沿用原有迁移备份和还原流程。上级目录已经链接到其他位置时，可在「已迁移」中管理。清理页仍使用原来的缓存清理范围。

| 模块 | 已实现 |
|---|---|
| 扫描 | Program Files / Program Files (x86) 子目录、AppData\Local（含 `Local\Programs`）、Roaming、LocalLow、ProgramData、用户目录下 `.xxx` 工具目录与 Documents 子目录、已知缓存目录；可选读取注册表卸载项（HKLM 64/32 + HKCU）并按 InstallLocation 合并；只读、可取消、并行统计大小；不跟随联接 |
| 风险分级 | 低 / 中 / 高 / 不迁，每项附原因与规则 ID；读取 `HKLM\SYSTEM\CurrentControlSet\Services` 的 ImagePath 识别**含服务/驱动**的目录；识别 `.sys` 驱动文件、内部联接、反作弊特征文件、安全软件、系统组件、MSI 安装 |
| 官方方式引导 | 商店应用（WindowsApps / Packages）→ 打开 `ms-settings:appsfeatures`；库文件夹（文档/下载…）→ 提示使用"属性 > 位置"；微信/QQ 文件 → 提示软件内"存储位置"。扩展点：`Core.Models.IOfficialMoveProvider` |
| 迁移 | junction 迁移，固定安全顺序（见 §4），每步写 journal，任一步失败自动反向回滚；执行前 Helper 再次复核计划与风险；改名遇拒绝访问时可在 Helper 中深度查找占用；顶层目录被保护锁定且找不到占用进程时，可自动改为逐个迁移大子目录 |
| 一键 | 只批量执行**已勾选的低风险**项；中/高风险逐项弹窗确认，高风险二次确认 |
| 已迁移管理 | 记录列表；删除 C 盘备份（仅在联接健康、备份名匹配时）；还原（从目标盘复制回 C 盘 → 校验 → 替换联接） |
| 迁移备份 | 扫描时识别 `原名.cdm-backup-时间戳` 残留备份，不作为迁移候选项；单独「迁移备份」页展示可回收大小，删除前校验联接与目标体积 |
| 路径复制 | 扫描/计划/已迁移/迁移备份列表：路径单元格可选中复制，右键复制源/目标、在资源管理器中打开；Ctrl+C 复制所选行；迁移结果框可复制全部 |
| 缓存清理 | 用户临时文件（>24h）、缩略图缓存、崩溃转储/WER、着色器缓存、Edge/Chrome/Firefox 网页缓存（可选，浏览器运行时跳过）、Windows\Temp（需管理员，>72h）；先预览后确认；白名单根目录；不跟随链接；日志 |
| 日志 | `%LOCALAPPDATA%\CDriveMigrator\logs\app-日期.log`；每个管理员任务的 `progress.log`、`journals\*.json`、`manifest-*.json`、`robocopy-*.log` |
| 签名提示 | 启动时用 WinVerifyTrust 检查主程序与 Helper 签名，未签名时如实提示 SmartScreen 可能拦截 |

**明确不做**：WinSxS `/ResetBase`、删除 Windows.old、SoftwareDistribution、Prefetch、`C:\Windows\Installer`、休眠/页面文件、还原点（UI 中"本工具不提供的清理项"列出原因）。

---

## 2. 目录结构

```
CDriveMigrator/
├─ CDriveMigrator.sln
├─ Directory.Build.props          # 统一产品名/公司/版本/版权（写入 VersionInfo）
├─ global.json                    # .NET 8 SDK（latestFeature 滚动）
├─ README.md
├─ build/
│  ├─ publish.cmd                 # 双击：一键生成独立运行包（自包含 win-x64）+ 便携 zip
│  ├─ build.ps1                   # 还原 → 测试 → 自包含 publish（默认）→ 自检 → zip（可选签名/安装包）
│  └─ sign.ps1                    # signtool SHA-256 + RFC3161 时间戳；保证目录中每个 exe/dll 都有有效签名
├─ installer/
│  └─ CDriveMigrator.iss          # Inno Setup 6：打包自包含目录，安装到 Program Files，不依赖 .NET
├─ src/
│  ├─ CDriveMigrator.Core/        # net8.0，无 UI：扫描、风险规则、计划校验、迁移引擎+回滚、清理、任务文件
│  │  ├─ Paths/       WinPath（Windows 路径语义，纯字符串，可跨平台测试）、KnownRoots
│  │  ├─ Risk/        RiskRuleEngine、RiskKeywords、ServiceImage(解析服务 ImagePath)
│  │  ├─ Scanning/    Scanner、DirectorySizer
│  │  ├─ Planning/    MigrationPlan、PlanValidator、MigrationPlanner、IPlanEnvironment
│  │  ├─ Migration/   MigrationEngine、MigrationJournal（回滚模型）、Manifest、IMigrationOperations
│  │  ├─ Cleanup/     CleanupCatalog、CleanupEngine、NotOfferedCleanups
│  │  ├─ Jobs/        HelperJob/HelperResult（任务文件 + SHA-256）、MigrationRecords
│  │  ├─ Platform/    [Windows] 注册表读取、WindowsMigrationOperations（robocopy/mklink/Restart Manager）
│  │  └─ Logging/
│  ├─ CDriveMigrator.Helper/      # net8.0-windows 控制台，manifest=requireAdministrator，执行完即退出
│  └─ CDriveMigrator/             # net8.0-windows WPF 主程序，manifest=asInvoker
└─ tests/
   └─ CDriveMigrator.Core.Tests/  # xUnit，net8.0，可在 Linux/macOS/Windows 运行
```

---

## 3. 在 Windows 上构建与运行

### 3.1 安装 SDK
任选其一：
- `winget install Microsoft.DotNet.SDK.8`
- 或从 <https://dotnet.microsoft.com/download/dotnet/8.0> 下载 **.NET 8 SDK (x64)**
- 或安装 Visual Studio 2022 17.8+，勾选"**.NET 桌面开发**"工作负载

验证：`dotnet --list-sdks` 显示 8.0.x。

### 3.2 构建 / 测试 / 调试运行
```powershell
cd CDriveMigrator
dotnet restore
dotnet test tests\CDriveMigrator.Core.Tests
dotnet build -c Debug
.\src\CDriveMigrator\bin\Debug\net8.0-windows\CDriveMigrator.exe
```
主程序以普通权限启动；`CDriveMigrator.Helper.exe` 会随构建复制到同一目录（主程序通过项目引用带上它）。
也可以在 Visual Studio 中打开 `CDriveMigrator.sln`，把 `CDriveMigrator` 设为启动项目直接 F5。

### 3.3 一键生成"独立运行"包（推荐）
开发机只需装 .NET 8 SDK（**最终用户什么都不用装**）。在仓库根目录：
```powershell
# 方式一：资源管理器里双击 build\publish.cmd
# 方式二：
.\build\build.ps1                                   # 自包含 win-x64 → out\win-x64\app + 便携 zip
.\build\build.ps1 -Installer                        # 同上，并生成安装包（需 Inno Setup 6：winget install JRSoftware.InnoSetup）
.\build\build.ps1 -Runtime win-arm64 -Installer     # Windows on ARM（骁龙等）设备
.\build\build.ps1 -Sign -CertThumbprint <指纹> -Installer   # 带签名的正式发布
```
产物：

| 产物 | 路径 | 大小（参考） | 说明 |
|---|---|---|---|
| 自包含发布目录 | `out\win-x64\app\` | 约 147 MB，约 250 个文件 | 主程序 + Helper + .NET 8/WPF 运行时在同一目录 |
| 便携包 | `out\CDriveMigrator-0.1.14-win-x64-portable.zip` | 约 62 MB | 普通 zip（非自解压），解压后双击 `CDriveMigrator.exe` |
| 安装包 | `out\installer\CDriveMigrator-Setup-0.1.14-win-x64.exe` | 预计略小于 zip（lzma2，未在 Linux 上生成） | 安装到 `C:\Program Files\CDriveMigrator` |
| ARM64 | `out\win-arm64\app\` | 约 161 MB | 同上，ARM64 原生 |

`build.ps1` 发布后会自检：两个 exe 在同一目录；`hostfxr.dll / hostpolicy.dll / coreclr.dll / PresentationFramework.dll / wpfgfx_cor3.dll` 存在；两个 `*.runtimeconfig.json` 都是自包含配置（含 `includedFrameworks`）。主程序项目里也有同样的 MSBuild 自检目标 `VerifyHelperSelfContained`。

也可以直接用 dotnet 命令（项目里已设为"指定 RID 时默认自包含"）：
```powershell
dotnet publish src\CDriveMigrator\CDriveMigrator.csproj -c Release -r win-x64 -o out\win-x64\app
```

#### 自包含 vs 框架依赖
| | 自包含（默认） | 框架依赖（`-FrameworkDependent` / `--self-contained false`） |
|---|---|---|
| 目标机要求 | 无（Windows 10 1809+ / 11，对应 CPU 架构） | 必须先装 **.NET 8 Desktop Runtime**（同架构），否则双击后提示缺少运行时 |
| 体积 | 约 150–160 MB（zip 约 62 MB） | 约 1 MB |
| .NET 安全更新 | 随本程序新版本一起发布（需重新打包） | 由系统/Windows Update 更新共享运行时 |
| 安装包 | 支持 | `-Installer` 会拒绝（安装包不假设目标机已装 .NET） |

两种形态都是**常规多文件目录**：`PublishSingleFile=false`、`IncludeNativeLibrariesForSelfExtract=false`、不压缩、不裁剪、不 ReadyToRun——没有"单文件自解压壳"形态（防误报约定，见 §7）。

### 3.4 安装包说明
`installer\CDriveMigrator.iss` 把自包含目录原样装到 `{Program Files}\CDriveMigrator`（主程序、Helper、运行时同一目录），有开始菜单项与标准卸载项。
**不**检测也**不**安装 .NET Desktop Runtime、VC++ 运行库或任何第三方组件（WPF 所需的 `vcruntime140_cor3.dll` 等已包含在自包含目录里）；不注册服务、不加自启动。
若发布目录不是自包含形态，脚本会在编译时报错。

### 3.5 在 Linux / macOS 上（仅开发用）
```bash
dotnet test tests/CDriveMigrator.Core.Tests        # Core 单元测试
dotnet build CDriveMigrator.sln                    # 也能编译 WPF/Helper（EnableWindowsTargeting=true），但不能运行
```

---

## 4. 工作原理

### 4.1 三个程序集
- **CDriveMigrator（WPF，asInvoker）**：扫描、展示风险、生成计划、用户确认、用户级缓存清理、记录管理。从不自己修改受保护目录。
- **CDriveMigrator.Helper（控制台，requireAdministrator）**：只做复制 / 改名 / 建联接 / 回滚 / 删备份 / Windows\Temp 清理。只在用户点击执行并确认后才启动，通过标准 UAC 同意框提权；窗口可见；执行完毕自动退出；**不常驻、不装服务**。
- **CDriveMigrator.Core（net8.0）**：所有逻辑，Windows 专属实现用 `[SupportedOSPlatform("windows")]` 标注并通过接口注入，便于测试。

### 4.2 主程序 ↔ Helper 通信（一次性任务文件）
1. 主程序把任务写到 `%LOCALAPPDATA%\CDriveMigrator\jobs\<guid>\job.json`（含计划、选项、发起者目录表、`ConfirmedByUser`）。
2. 以 `CDriveMigrator.Helper.exe --job <path> --sha256 <hash>` 启动（`UseShellExecute=true`，UAC 由 manifest 触发；用户拒绝 → 提示"已取消，未执行任何操作"）。
3. Helper 校验：文件位于 `jobs\<guid>\`、SHA-256 与命令行一致（防止启动后被替换）、未过期（30 分钟）、已确认、目录表与本机一致；然后**用规则引擎重新复核整个计划**（防止计划文件把高风险降级为低风险）。
4. Helper 写 `progress.log`（主程序实时显示）与 `result.json`，退出。

### 4.3 迁移安全顺序（每项）
| # | 步骤 | 失败时 |
|---|---|---|
| 1 | 预检：源存在且不是联接；目标不存在或为空；执行前复核风险（重新统计 `.sys`、内部联接、反作弊特征、服务） | 中止，无改动 |
| 2 | 检测占用：进程映像路径位于目录下 + Restart Manager 查询文件锁 | — |
| 3 | 关闭进程：`CloseMainWindow`（像点 ×，可提示保存），超时后仅在用户勾选时强制结束 | 中止，无改动 |
| 4 | 空间预检：估计大小 × 1.1 + 1 GB | 中止 |
| 5 | 备份清单：枚举所有文件（相对路径、大小、时间），保存为 `manifest-*.json`；发现内部联接/驱动/不可读条目则中止 | 中止 |
| 6 | `robocopy src dst /E /COPY:DATS /DCOPY:DAT /XJ /R:1 /W:1 /MT:8`（退出码 ≥ 8 视为失败） | 删除目标副本 |
| 7 | 校验：目标文件逐个比对清单（缺失/大小不一致）；不一致时最多 3 次定点补拷；WPS 占用多轮清理与服务停启（再确认进程已退出 → 只补拷不一致文件 → 以源当前状态为准再校验，源仍在变化则失败，见 §8.1） | 删除目标副本 |
| 8 | 关键切换前再查一次占用；原目录改名为 `原名.cdm-backup-yyyyMMddHHmmss` | 删除目标副本 |
| 9 | `mklink /J 原路径 目标`，并读回联接目标核对 | 备份改回原名、删目标副本 |
| 10 | 冒烟：通过联接枚举、读取样本文件、写入并删除探测文件 | 删联接、备份改回、删目标副本 |
| 11 | （可选）删除 C 盘备份；失败只警告，不回滚 | — |

journal 在每一步前后写盘（`journals\journal-*.json`），记录 `TargetCreated / SourceRenamed / JunctionCreated / BackupPath` 等标志；回滚只在"原数据已确认回到原位"后才删除目标副本。回滚失败时结果为 `RollbackFailed`，并在提示中给出备份路径，**请勿删除**。

> 迁移成功后 C 盘空间**不会立刻释放**——备份仍在 C 盘。请先确认程序正常，再在「③ 已迁移」或「④ 迁移备份」中删除备份。

### 4.4 风险分级规则摘要
| 等级 | 典型目录 | 一键 |
|---|---|---|
| 不迁 | `C:\Windows`、各关键根目录本身、`WindowsApps`/`Packages`（商店应用）、`Common Files`、`Windows Defender` 等系统组件、驱动/硬件厂商目录、`ProgramData\Microsoft`、`Package Cache`、`Local\Microsoft`、`Roaming\Microsoft`、Temp、库文件夹本身、其他用户目录、**注册了服务/驱动的目录**、含 `.sys`、含内部联接、安全软件（Defender/卡巴斯基/火绒/360/电脑管家…）、反作弊（EAC/BattlEye/Vanguard/ACE…）、`SystemComponent=1` | 否 |
| 高 | `Program Files` 下的普通程序、`ProgramData` 其他目录、MSI 安装的程序、系统盘其他未知目录 | 否（二次确认） |
| 中 | `Local\Programs\*`（用户级安装）、AppData 应用数据、用户目录下工具目录、聊天软件文件夹、有不可读条目 | 否（单独确认） |
| 低 | `.nuget\packages`、`.gradle`、`.m2`、npm/pip/Yarn/pnpm 缓存、Go/Cargo 缓存、JetBrains 缓存、Android SDK、名称以 Cache 结尾的 Local 目录等 | 是 |

完整规则在 `src/CDriveMigrator.Core/Risk/`，每条结果都带规则 ID（如 `R-SERVICE`、`R-CACHE`），便于审计与扩展。

---

## 5. 使用流程
1. **① 扫描**：设置最小大小，点"开始扫描"（只读）。默认隐藏"不迁"项，可勾选显示。带"官方方式"按钮的项请优先用系统/软件自带方式。**加入迁移计划后该项会立刻从扫描列表移除**；重新扫描时：本工具已成功迁移且 C 盘仍是联接的项不再显示，仅加入计划未迁成功的会再出现；若曾迁移但路径被程序重建为真实目录则仍显示并标注。本工具留下的 `原名.cdm-backup-*` 目录不会作为迁移候选项。列表中的路径可选中复制；右键可复制路径或在资源管理器中打开。Ctrl+C 复制所选行的源路径（有目标时为「源 + Tab + 目标」）；若路径单元格内已选中文字，则只复制该文字。目标根目录旁有「复制」和「在资源管理器中打开」。
2. 选择目标根目录（默认自动推荐空间最大的非系统 NTFS 固定盘，如 `D:\CDriveMigrator`），勾选项目 →"加入迁移计划"。目标路径为 `目标根\C\原相对路径`。
3. **② 迁移计划**：查看校验状态；"一键执行低风险项"或"逐项确认执行选中项"。确认后 Windows 弹出 UAC。
4. **③ 已迁移 / 还原**：确认程序正常后删除备份释放空间；或还原到 C 盘。
5. **④ 迁移备份**：列出扫描到的残留备份及可回收大小。删除前校验原路径是否为指向现有目标的联接、且目标体积/文件数不低于备份；未通过时警告并需确认。删除由管理员组件执行，会先清除只读属性，成功后记录状态为「备份已删除」。
6. **⑤ 缓存清理**：先"预览"，勾选后"清理"，会再次确认。
7. **⑥ 日志**：查看/打开日志与任务目录。

---

## 6. 风险与免责
- 联接对绝大多数程序透明，但**无法保证**所有程序兼容：某些程序的更新器/修复程序/卸载程序、带完整性校验的程序、反作弊、安全软件可能异常。本工具对后几类直接拒绝迁移。
- 目标盘必须是本地固定 NTFS/ReFS 盘。目标盘被拔出、换盘符或损坏时，原路径会失效，相关程序无法运行。
- 卸载本工具**不会**撤销已完成的迁移；`%LOCALAPPDATA%\CDriveMigrator\records.json` 会保留，以便重装后还原。
- 删除备份后无法快速回滚（仍可"还原"，即从目标盘复制回来）。
- 迁移前请备份重要数据。本软件按"现状"提供，不对数据丢失或程序损坏承担责任。

---

## 7. 降低杀软误报：做法与签名发布指南

**原则：只用正当的产品实践让软件"可识别、可追溯、行为透明"，不使用任何规避/对抗检测技术。** 如果某个安全产品仍然拦截，正确做法是提交误报申诉，而不是修改程序去绕过它。

### 7.1 实现上已遵守
| 做法 | 本项目中的落实 |
|---|---|
| 不加壳、不压缩、不强混淆 | 未使用 UPX/任何壳、无混淆器；自包含但**多文件**：`PublishSingleFile=false`、`IncludeNativeLibrariesForSelfExtract=false`、`EnableCompressionInSingleFile=false`、`PublishTrimmed=false`，普通 `dotnet publish` 目录形态；便携包是普通 zip 而非自解压 exe |
| 不注入、不钩子、不读写其他进程内存 | 只用 `QueryFullProcessImageName`（最低查询权限）与 Restart Manager 查询占用；关闭进程先 `CloseMainWindow`，强制结束需用户勾选 |
| 不隐藏、不持久化 | 无服务、无计划任务、无 Run 键、无自启动；Helper 控制台窗口可见并显示正在做什么，执行完即退出 |
| 不碰系统关键项 | 不修改引导配置（BCD）、不改 WinSxS、不删 Windows.old、不改注册表（注册表**只读**） |
| 标准 UAC | 主程序 `asInvoker`；Helper 用 manifest `requireAdministrator`，由系统同意框提权；没有任何 UAC 绕过 |
| 公开 API / 系统自带工具 | 复制用 `%SystemRoot%\System32\robocopy.exe`，联接用 `cmd.exe /d /c mklink /J`（绝对路径、拒绝 `%` 等字符），签名检查用 `WinVerifyTrust` |
| 完整版本信息 | `Directory.Build.props` 统一 Product/Company/Copyright/Version/Description，写入 exe 的 VersionInfo；manifest 带 assemblyIdentity 与 supportedOS |
| 规范安装 | Inno Setup 安装到 `Program Files`，标准卸载项；运行数据只写 `%LOCALAPPDATA%\CDriveMigrator` |
| 诚实提示 | 未签名时 UI 顶部黄色提示：SmartScreen/安全软件可能提示"未知发布者"或拦截 |
| 不联网 | 程序没有任何网络访问代码 |

### 7.2 签名与发布步骤（建议）
1. **获取代码签名证书**：
   - **EV 代码签名证书**（推荐）：存放在硬件令牌/云 HSM 中，历史上能更快建立 SmartScreen 信誉。
   - **OV 代码签名证书**：成本较低，需要一段时间积累下载信誉。
   - 自签名证书只能用于内部测试，对外发布无效。
2. **在 Windows 上构建**（不要在 Linux 交叉生成后直接发布）：`.\build\build.ps1`（默认自包含）
3. **签名发布目录**：`.\build\sign.ps1 -Path out\win-x64\app -CertThumbprint <指纹>`（SHA-256 摘要 + RFC3161 时间戳；时间戳保证证书过期后签名仍有效）。
   - `CDriveMigrator.exe`、`CDriveMigrator.Helper.exe`、`CDriveMigrator*.dll` **总是**用你的证书签名；
   - 自包含带来的 .NET 运行时 exe/dll 大多已有 **Microsoft 有效签名**，默认保留原签名不动；没有有效签名的文件（如有）用你的证书补签；
   - 脚本最后校验**目录内全部 exe/dll 均为有效签名**，否则失败。需要全部改为你的签名时加 `-AllFiles`（一般不推荐，会替换微软签名）。
   - 签名必须在打 zip / 安装包**之前**完成（`build.ps1 -Sign` 已按此顺序执行）。
4. **签名安装包与卸载程序**：在 Inno Setup 中配置 `signtool` 并启用 `SignTool=` / `SignedUninstaller=yes`。
5. **验证**：`signtool verify /pa /v out\win-x64\app\CDriveMigrator.exe`；右键 > 属性 > 数字签名。
6. **提交误报/白名单**：
   - Microsoft Defender：<https://www.microsoft.com/wdsi/filesubmission>（选"软件开发者"，提交签名后的安装包）。
   - 国内常见安全软件（如 360、火绒、腾讯电脑管家）均有开发者误报申诉/白名单入口，提交签名后的安装包与说明。
   - 可上传 VirusTotal 自查（注意文件会被共享给安全厂商）。
7. **保持一致**：每次发布使用同一证书、同一发布者名称、递增版本号；通过 HTTPS 官网分发并公布 SHA-256。
8. **避免可疑形态**：不要把程序再打成自解压包或单文件压缩包；不要从下载器动态拉取 exe；不要在安装时静默关闭安全软件。

### 7.3 明确禁止（本项目不做，也不接受此类贡献）
加壳/加密载荷、反调试/反沙箱、内存加载、进程注入/镂空、关闭或干扰安全软件、UAC 绕过、伪装成系统文件名、隐藏窗口常驻、修改 hosts/防火墙/引导项，以及任何以"免杀"为目的的修改。

---

## 8. 故障排查

### 8.1 校验失败："大小不一致 … DIPS-wal / journal.baj"（豆包等 Chromium/Electron 应用）
**现象**：迁移 `AppData\Local\Doubao` 这类目录时报"校验失败：大小不一致 2；示例：大小:User Data\Profile 3\DIPS-wal…"，并自动回滚。

**原因**：豆包、飞书、钉钉、VS Code、Cursor、新版微信等基于 Chromium/Electron/WebView2，其 `User Data` 中的 SQLite WAL（`*-wal`、`*-journal`）、磁盘缓存 `journal.baj`、LevelDB（`LOG`、`LOCK`、`MANIFEST-*`）等文件只要程序**任何一个进程**还活着就会被改写。常见情况：主窗口关了，但托盘/后台进程、更新进程或 `msedgewebview2.exe` 子进程仍在运行；这些进程的 exe 往往不在该目录下，旧版本只按 exe 路径识别，因而漏检。

**v0.1.1 的处理**：
1. 占用检测增加"进程名与应用目录名一致"（如 `Doubao.exe` ↔ `Local\Doubao`）和优先探测 `LOCK / lockfile / *-wal / Cookies` 等锁文件的 Restart Manager 查询。
2. 校验失败后最多 3 次**定点补拷**：每次先再确认/关闭占用进程 → 只补拷缺失或大小不一致的文件 → 以**源目录当前状态**为准更新清单（逐项写日志）→ 完整再校验。
3. 只有"目标与源一致，且补拷期间源文件不再变化"才继续改名/建联接；若源文件仍在变化，判定仍有程序在写，**失败并回滚**，提示彻底退出该应用。不会为了通过而放宽比较或丢弃任何文件。
4. 改名后再检查一次是否仍有进程持有文件（有些程序允许被改名但会继续写入），有则回滚。

**用户该怎么做**：
- 迁移前**彻底退出**该应用：右键系统托盘图标选择"退出"；再打开 任务管理器 > 详细信息，结束名称含 `Doubao` 的进程（以及属于它的 `msedgewebview2.exe`，在"进程"页展开该应用可看到）。
- 或在迁移计划中勾选"允许请求关闭占用程序"（默认开）以及必要时的"关闭超时后强制结束"（可能丢失未保存内容）。
- 失败提示中会列出识别到的进程名与 PID；日志 `jobs\<id>\progress.log` 中有每次补拷的文件清单。


### 8.2 WPS / kingsoft（`AppData\Roaming\kingsoft`）

**现象**：强制结束后仍出现新 PID 的 `wpscloudsvr`、`wps`、`promecefpluginhost`。

**原因**：WPS 云服务（Windows 服务）会把进程拉起来；只杀进程不够。

**v0.1.2 的处理**：
1. 识别 WPS 相关进程别名（wps / wpscloudsvr / promecefpluginhost / ksolaunch 等）；
2. 强制结束时杀掉整棵进程树，并**重新扫描**占用（不信任旧 PID）；
3. 可勾选「迁移前临时停止相关 Windows 服务」：按名称/显示名模式匹配 WPS/Kingsoft 服务并 Stop，成功或回滚后尝试 Start（**不改**开机启动类型）；
4. 多轮（默认 3）：关进程 → 停服务 → 等待 → 再扫描；仍占用则失败并提示到 `services.msc` 手动停「WPS 云服务」。

**请你**：退出 WPS（托盘）、任务管理器结束残留、迁移计划勾选强制结束 + 临时停服务；若仍失败，在 `services.msc` 手动停止 WPS 相关服务后再试。`AppData\Roaming\kingsoft` 仍为可迁（中/高风险），不会整条标成「不迁」。

### 8.3 其他
- 提示"用户在 UAC 提示中取消了提权"：未执行任何操作，重新点击执行并在 UAC 中选"是"。
- 提示"管理员组件未返回结果"：Helper 窗口被关闭或被安全软件拦截；检查安全软件隔离区（未签名版本更容易出现）。


### 8.4 改名失败「Access denied / 拒绝访问」（如 AppData\Roaming\Tencent）

复制与校验已通过，但把源目录改名为备份时被拒绝。v0.1.4 会先清除只读属性，并有限次重试：每次重试前用 Restart Manager（含注册目录本身）查找占用进程；若计划允许强制结束则结束整棵进程树（不杀 explorer/Defender/关键系统进程）；杀不了则在错误信息中列出进程名、PID 与映像路径。若仍无进程：提示可能是杀毒/搜索索引/受控文件夹访问。

**v0.1.5 的补充**：当 Restart Manager 与独占打开探测仍找不到占用进程、或改名仍被拒绝访问时，管理员 Helper 会按需做一次「深度查找占用」。做法与「资源监视器」查看关联句柄、以及 Sysinternals Handle 相同：用文档化的 `NtQuerySystemInformation(SystemExtendedHandleInformation)` 枚举句柄，`DuplicateHandle` 到本进程后只查询类型为 File、且 `GetFileType` 为磁盘文件的名称（先确认是磁盘文件句柄再查名称；名称查询在工作线程上限时约 200ms，避免在管道等对象上卡住。v0.1.8 起不再按 GrantedAccess 提前跳过，以免漏掉服务进程持有的数据库文件句柄），再用 `QueryDosDevice` 把 `\Device\HarddiskVolumeN\...` 转成盘符路径，判断是否等于或位于迁移源目录下。总时限约 15 秒，可取消。日志会写「深度查找占用：发现 N 个进程占用 …」（进程名、PID、映像路径、句柄样例）。若计划勾选了「关闭超时后强制结束」，则对不在保护名单中的进程结束整棵进程树；explorer、svchost、MsMpEng 等受保护进程不会被结束，错误信息会明确说明，并建议关闭该文件夹中打开的资源管理器窗口、暂停 Defender 扫描或将目录加入受控文件夹访问允许列表后再试。本工具**不会**关闭其他进程中的句柄，也不会做注入或加载驱动。

**v0.1.7 的补充（腾讯自我保护等）**：若深度查找仍「未识别到具体占用进程」，多半不是普通程序占着文件，而是筛选器驱动或受保护进程在拦截对顶层目录（例如 `AppData\Roaming\Tencent`）的改名。腾讯的 QQProtect 等自我保护组件就不会以进程句柄的形式出现，资源监视器和本工具的句柄扫描都看不到。此时不要再去结束系统进程或改动驱动。默认开启「顶层目录被锁时自动改为迁移子目录」：顶层尝试会按原流程完整回滚（删除目标盘上的副本），然后把体积达到阈值（默认 50 MB）的直接子目录（如 `WeChat`、`QQ` 数据目录）逐个按完整迁移流水线处理，每个子目录独立 journal 与回滚。名称含 Protect / QQPCMgr / QQPCRTP / TSVulFw / QMDL / TxGameAssistant 等保护组件的目录、含 `.sys` 的目录，以及风险复核为「不迁」的目录会被跳过。某个大子目录同样改名失败时，最多再往下拆一层（总共两层）。C 盘上的顶层目录保持为普通文件夹，已迁走的子目录在原位置是联接；扫描时父目录若剩余体积仍够大仍会列出，且大小不计入已迁走的联接子目录。深度查找日志会写明系统句柄总数、已检查的 File 句柄数、无法打开的进程（可能是受保护进程）以及（若能列出）已加载的文件系统筛选器名称，仅作诊断，不会对筛选器做任何操作。

## 9. 已知限制（MVP）
- **Chromium/Electron 应用（豆包、飞书、VS Code 等）必须完全退出（含托盘和后台进程）才能迁移**；只要还有进程在写 User Data，迁移会在补拷重试后失败并回滚。
- **未在 Windows GUI 上实测**；Windows 专属代码路径（robocopy、mklink、UAC 启动、Restart Manager、WinVerifyTrust、WPF 界面）需在 Windows 上验证。
- 只处理**当前用户**的用户目录；"其他用户目录"一律不迁。
- 主程序与 Helper 用任务文件通信：同一用户、同一完整性级别的恶意程序理论上可在提交前篡改任务文件。已用哈希参数、过期时间、Helper 侧规则复核缓解，但不是严格的安全边界（UAC 本身也不把同用户进程视为边界）。
- 占用检测：Restart Manager 只注册目录根和最多约 300 个最可能被锁定的文件（另加独占试开命中）；查询在工作线程上限时约 20 秒。试开文件最多约 1500 个、约 10 秒，并跳过云盘占位文件。检测占用整体约 35 秒时限。v0.1.5 起在改名仍被拒绝时会由管理员 Helper 做一次有时限（约 15 秒）的深度查找占用，仍可能漏掉筛选器驱动或受控文件夹访问的锁定。v0.1.7 起在这种「拒绝访问且找不到可结束的占用进程」的情况下，默认自动改为逐个迁移符合条件的大子目录。服务占用无法用 `CloseMainWindow` 关闭（此类目录通常已被"含服务"规则拦截）。被关闭的程序不会自动重启。深度查找不会关闭其他进程中的句柄。
- 校验比对文件存在与大小，不做全量哈希（性能考虑）；robocopy `/XJ` 跳过内部联接——因此含内部联接的目录直接拒绝迁移。
- 风险规则基于路径、关键字与内容特征，可能有漏判/误判；关键字表在 `RiskKeywords.cs`，欢迎补充。
- 不支持：迁移到网络盘/可移动盘/FAT32/exFAT、跨机器、商店应用的程序化移动（只做引导）、库文件夹的程序化移动（只做引导）。
- "还原"总是从目标盘复制回来（因为迁移后数据写在目标盘，旧备份已过期），需要 C 盘有足够空间。
- 自包含包体积约 150–160 MB；内置的 .NET 运行时不会随 Windows Update 更新，.NET 发布安全补丁后需要重新构建并发布新版本（升级 SDK 后重新运行 `build.ps1` 即可带上新运行时）。
- 每种 CPU 架构需要单独的包（win-x64 / win-arm64）；x64 包在 ARM64 Windows 上可通过系统仿真运行，但建议用原生 arm64 包。未提供 32 位（win-x86）包。
- 从网上下载的 zip 解压后文件带"网络来源"标记，未签名时 SmartScreen 会提示；签名并积累信誉后改善。
- 界面只有中文。应用图标为深蓝金属风格（`Assets/app.ico`，多尺寸 PNG-in-ICO）。
- 没有自动更新、没有遥测。

## 10. 测试
`tests/CDriveMigrator.Core.Tests` 覆盖：
- `WinPath`：规范化、`\\?\`/`\??\` 前缀、大小写、`Program Files` vs `Program Files (x86)` 前缀陷阱、`..` 解析。
- 风险规则：约 45 个典型路径的等级、服务/驱动/反作弊/安全软件/内部联接/系统组件/MSI 升级、官方方式提示、关键字误报。
- 服务 ImagePath 解析（引号、参数、`\SystemRoot\`、`\??\`、`%SystemRoot%`）。
- 计划校验：一键仅低风险、中高风险需确认、风险降级被拒、同盘/可移动盘/FAT32/UNC/盘根/非空目标/重叠/空间不足/不安全字符。
- 校验补拷（复现豆包实测）：清单后 2 个文件大小变化 → 补拷后通过；复制丢文件 → 补拷后通过；应用删除文件 → 记录并移出清单；可变文件持续写入且有无法关闭的后台进程 → 明确失败（含进程名/PID 与退出提示）并回滚；持续写入但识别不到进程 → 3 次后失败；改名后仍有进程持有文件 → 回滚；可变文件/进程名匹配分类。
- 占用检测时限：缓慢 Restart Manager / 独占试开在预算内返回部分结果；云盘占位跳过；单次枚举；心跳日志；清理占用总时限。
- 迁移引擎（内存文件系统）：成功顺序；复制/改名/建联接/冒烟各步失败后完整回滚；校验失败不碰源；占用进程；空间不足；还原；删除备份的安全检查；journal 持久化。
- 子目录回退：仅在无占用/仅不可杀进程的改名拒绝访问时触发；保护组件名单与体积阈值；深度上限 2；单子目录失败不影响已成功项；records 按子目录写入；父目标已存在不冲突；扫描大小不计入联接子目录；深度查找日志明细。
- 清理引擎（真实临时目录）：只删旧文件、保留根、白名单、不跟随符号链接、链接根拒绝、通配展开、文件模式、浏览器运行时跳过、目录表不含危险项。
- 任务文件：往返、篡改检测、未确认拒绝、目录位置校验、目录表伪造拒绝、记录合并。
- 路径复制：单行/多行源、目标、「源 -> 目标」、Ctrl+C 的 Tab 格式、缺目标、命令可执行性、剪贴板失败状态、联接源打开文件夹而非定位选中。
- 残留备份：识别 `MakeBackupPath` 生成的 `*.cdm-backup-*` 名称；扫描候选项跳过备份目录并单独列出；联接/目标/记录校验；不安全时拒绝删除、确认后强制删除并清除只读；记录更新为 BackupDeleted。
- 占用与服务：AndrowsSvr 等按进程名匹配（映像可在源目录外）；句柄路径匹配源目录的子文件夹；占用进程若承载专用 Windows 服务则临时停止而非只杀进程；失败信息含被占用文件路径。
- robocopy 日志：按 OEM 代码页解码控制台输出；解析 UTF-16 `/UNILOG` 失败行；退出码 ≥ 8 时清理占用并重试一次；仍失败时列出失败路径并提示退出 Chrome。

## 11. 更新记录
- **v0.1.9** 「迁移备份」页新增「查看差异」（按钮、右键菜单、安全检查对话框的第三个选项）：后台只读对比备份与目标的第一、二层子目录，列出两边大小/文件数和「仅在备份中」的内容，按差异降序；update/cache/temp/download/log/crash/installer/package 等标为「缓存/更新，可安全删除」，被新版本取代的旧版本号目录标为「旧版本」，其余为「需确认」，并给出结论行；60 秒上限、可取消、跳过联接，文字可选中并「复制全部」。删除备份时先删掉所有能删的内容（去只读、重试）；仍被占用的文件（如被 explorer.exe 作为右键菜单扩展加载的 DLL）用 Windows 标准的 `MoveFileEx(..., MOVEFILE_DELAY_UNTIL_REBOOT)` 登记重启后删除，再登记其父目录与备份根目录；只读地查明占用者（Restart Manager + 句柄表），不结束受保护进程、不关闭句柄、不用驱动。记录状态 `BackupPendingReboot`，重启后启动时自动改为「备份已删除」。分卷脚本 `build/split-package.sh` / `split-package.ps1` 按 `build/join.cmd.template` 生成 join.cmd（CRLF、纯 ASCII、检查分卷、SHA256 校验、结尾 pause）与 SHA256SUMS.txt；`build.ps1 -Split` 一并生成。
- **v0.1.8** 源/目标路径可复制、右键菜单、在资源管理器中打开；结果框可复制。扫描不再把本工具留下的 `*.cdm-backup-*` 目录当作可迁移项，改在「迁移备份」页校验后删除并显示可回收大小。识别腾讯应用宝 AndrowsSvr 等占用（含映像在源目录外的情况）；深度查找不再按 GrantedAccess 提前跳过，以便匹配源目录子文件夹中的文件句柄。占用进程若承载专用 Windows 服务，则临时停止并在迁移后恢复，而不是只结束进程。robocopy 按 OEM 代码页解码控制台输出，读取 UTF-16 日志中的失败文件，退出码 ≥ 8 时先清理占用再重试一次，并在浏览器配置文件失败时提示彻底退出 Chrome（含后台运行）。
- **v0.1.7** 顶层目录被保护锁定时自动改为逐个迁移大子目录；深度查找日志明细与过滤驱动诊断。
- **v0.1.6** 修复检测占用阶段在文件很多的目录上长时间卡住；增加分步进度与心跳日志；禁用控制台快速编辑防误暂停。
- **v0.1.5** 更换应用图标（深蓝金属风格）；改名遇拒绝访问且 Restart Manager 未找到占用进程时，在管理员组件中进行「深度查找占用」（与资源监视器 / Sysinternals Handle 相同的公开做法：把句柄复制到本进程后查询文件名，不关闭其他进程的句柄、不做注入、不加载驱动）。
