<#
.SYNOPSIS
  构建、测试并发布 CDriveMigrator（Windows）。默认输出"独立运行"包：自包含 .NET 运行时，目标机无需安装 .NET 或任何其他组件。

.DESCRIPTION
  两种发布形态：
    自包含（默认）        out\<rid>\app   约 150-160 MB / 约 250 个文件。带完整 .NET 8 + WPF 运行时，拷贝或安装后即可运行。
    框架依赖（-FrameworkDependent） 约 1 MB。目标机必须先安装 ".NET 8 Desktop Runtime"（与 CPU 架构一致），否则无法启动。
  两种形态都是常规多文件目录：不单文件、不自解压、不压缩、不裁剪、不 ReadyToRun（防误报约定，见 README）。

.EXAMPLE
  .\build\build.ps1                                   # 自包含 win-x64 + 便携 zip
  .\build\build.ps1 -Runtime win-arm64                # 自包含 ARM64（骁龙等 Windows on ARM 设备）
  .\build\build.ps1 -FrameworkDependent               # 框架依赖（需目标机装 .NET 8 Desktop Runtime）
  .\build\build.ps1 -Sign -CertThumbprint ABCD...     # 发布后签名
  .\build\build.ps1 -Split                           # 额外生成 out\split-<版本>\ 分卷（≤19MB）+ join.cmd + SHA256SUMS.txt
  .\build\build.ps1 -Installer                        # 额外调用 Inno Setup 生成安装包（需已安装 Inno Setup 6）
#>
param(
    [string]$Configuration = "Release",
    [ValidateSet("win-x64", "win-arm64")][string]$Runtime = "win-x64",
    [switch]$FrameworkDependent,
    [switch]$SkipTests,
    [switch]$NoZip,
    [switch]$Sign,
    [string]$CertThumbprint,
    [string]$PfxPath,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$Installer,
    [switch]$Split,
    [int]$PartMB = 19
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

[xml]$props = Get-Content -LiteralPath (Join-Path $root "Directory.Build.props") -Raw -Encoding UTF8
$version = ($props.Project.PropertyGroup | Where-Object { $_.VersionPrefix } | Select-Object -First 1).VersionPrefix
$selfContained = -not $FrameworkDependent
$mode = if ($selfContained) { "自包含（免装 .NET）" } else { "框架依赖（需 .NET 8 Desktop Runtime）" }

Write-Host "== CDriveMigrator $version  $Runtime  $mode" -ForegroundColor Cyan
dotnet --version
if ($LASTEXITCODE -ne 0) { throw "未找到 dotnet，请先安装 .NET 8 SDK：winget install Microsoft.DotNet.SDK.8" }

Write-Host "== restore" -ForegroundColor Cyan
dotnet restore CDriveMigrator.sln
if ($LASTEXITCODE -ne 0) { throw "还原失败" }

if (-not $SkipTests) {
    Write-Host "== test" -ForegroundColor Cyan
    dotnet test tests\CDriveMigrator.Core.Tests -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw "单元测试失败" }
}

$suffix = if ($selfContained) { "" } else { "-fdd" }
$out = Join-Path $root "out\$Runtime$suffix\app"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

Write-Host "== publish → $out" -ForegroundColor Cyan
# 主程序与 Helper 一起发布到同一目录（主程序项目引用 Helper，并把相同的 RID/自包含设置传给它）
dotnet publish src\CDriveMigrator\CDriveMigrator.csproj -c $Configuration -r $Runtime `
    --self-contained $($selfContained.ToString().ToLower()) `
    -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishReadyToRun=false `
    -p:IncludeNativeLibrariesForSelfExtract=false -p:DebugType=embedded -o $out
if ($LASTEXITCODE -ne 0) { throw "发布失败" }

# 自检
foreach ($f in @("CDriveMigrator.exe", "CDriveMigrator.Helper.exe")) {
    if (-not (Test-Path (Join-Path $out $f))) { throw "发布目录缺少 $f" }
}
if ($selfContained) {
    foreach ($f in @("hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "PresentationFramework.dll", "wpfgfx_cor3.dll")) {
        if (-not (Test-Path (Join-Path $out $f))) { throw "自包含发布缺少运行时文件 $f" }
    }
    foreach ($rc in @("CDriveMigrator.runtimeconfig.json", "CDriveMigrator.Helper.runtimeconfig.json")) {
        if (-not ((Get-Content (Join-Path $out $rc) -Raw) -match "includedFrameworks")) { throw "$rc 不是自包含配置" }
    }
}

if ($Sign) {
    & (Join-Path $PSScriptRoot "sign.ps1") -Path $out -CertThumbprint $CertThumbprint -PfxPath $PfxPath -TimestampUrl $TimestampUrl
}

$size = (Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
$count = (Get-ChildItem $out -Recurse -File).Count
Write-Host ("发布完成：{0}  （{1} 个文件，{2:N0} MB）" -f $out, $count, $size) -ForegroundColor Green

if (-not $NoZip) {
    # 便携包：普通 zip（不是自解压 exe），解压后直接运行 CDriveMigrator.exe
    $zip = Join-Path $root "out\CDriveMigrator-$version-$Runtime$suffix-portable.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip -CompressionLevel Optimal
    Write-Host ("便携包：{0}（{1:N0} MB）" -f $zip, ((Get-Item $zip).Length / 1MB)) -ForegroundColor Green
    if ($Split) {
        # 分卷 + join.cmd（模板 build\join.cmd.template）+ SHA256SUMS.txt
        & (Join-Path $PSScriptRoot "split-package.ps1") -Zip $zip -OutDir (Join-Path $root "out\split-$version") -PartMB $PartMB
    }
}

if ($Installer) {
    if (-not $selfContained) { throw "安装包只支持自包含发布（不假设目标机已装 .NET）" }
    $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw "未找到 Inno Setup 6（ISCC.exe）。安装：winget install JRSoftware.InnoSetup" }
    $arch = if ($Runtime -eq "win-arm64") { "arm64" } else { "x64" }
    & $iscc "/DArch=$arch" "/DAppVersion=$version" (Join-Path $root "installer\CDriveMigrator.iss")
    if ($LASTEXITCODE -ne 0) { throw "安装包编译失败" }
}
