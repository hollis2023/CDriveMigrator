<#
.SYNOPSIS
  对发布目录做 Authenticode 签名（SHA-256 + RFC3161 时间戳）。

.DESCRIPTION
  默认策略（推荐）：
    - 本项目自己的 CDriveMigrator*.exe / CDriveMigrator*.dll：总是签名（两个 exe 必签）；
    - 其他 exe/dll（自包含带来的 .NET 运行时文件）：已有有效签名（通常是 Microsoft 签名）的保留原签名不动，
      没有有效签名的才用你的证书签名——保证目录里每个 exe/dll 都有有效签名。
  -AllFiles：对目录里所有 exe/dll 都用你的证书签名（会替换 Microsoft 原签名，一般不推荐）。

.EXAMPLE
  .\build\sign.ps1 -Path out\win-x64\app -CertThumbprint 0123ABCD...
  .\build\sign.ps1 -Path out\win-x64\app -PfxPath my.pfx
#>
param(
    [Parameter(Mandatory = $true)][string]$Path,
    [string]$CertThumbprint,
    [string]$PfxPath,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$AllFiles
)
$ErrorActionPreference = "Stop"

function Find-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kits = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
    $found = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "\\x64\\" } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $found) { throw "找不到 signtool.exe，请安装 Windows SDK（签名工具组件）" }
    return $found.FullName
}

$signtool = Find-SignTool
$all = Get-ChildItem $Path -Recurse -Include "*.exe", "*.dll" -File
$ours = $all | Where-Object { $_.Name -like "CDriveMigrator*" }
if (-not ($ours | Where-Object { $_.Name -eq "CDriveMigrator.exe" }) -or -not ($ours | Where-Object { $_.Name -eq "CDriveMigrator.Helper.exe" })) {
    throw "在 $Path 中没有找到 CDriveMigrator.exe 和 CDriveMigrator.Helper.exe"
}

$toSign = @()
$kept = 0
foreach ($f in $all) {
    if ($AllFiles -or $f.Name -like "CDriveMigrator*") { $toSign += $f; continue }
    $sig = Get-AuthenticodeSignature $f.FullName
    if ($sig.Status -eq "Valid") { $kept++ } else { $toSign += $f }
}

$signArgs = @("sign", "/fd", "SHA256", "/tr", $TimestampUrl, "/td", "SHA256", "/d", "C盘迁移助手")
if ($CertThumbprint) { $signArgs += @("/sha1", $CertThumbprint) }
elseif ($PfxPath) {
    $sec = Read-Host "PFX 密码" -AsSecureString
    $plain = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
    $signArgs += @("/f", $PfxPath, "/p", $plain)
}
else { $signArgs += "/a" }  # 自动选择最合适的证书

foreach ($f in $toSign) {
    Write-Host "签名 $($f.Name)"
    & $signtool @signArgs $f.FullName
    if ($LASTEXITCODE -ne 0) { throw "签名失败：$($f.FullName)" }
}

# 最终校验：目录里每个 exe/dll 都必须有有效签名
$bad = $all | Where-Object { (Get-AuthenticodeSignature $_.FullName).Status -ne "Valid" }
if ($bad) { throw "以下文件签名无效：`n$($bad.FullName -join "`n")" }
Write-Host "签名完成：新签 $($toSign.Count) 个，保留原有效签名 $kept 个；全部 $($all.Count) 个 exe/dll 校验通过" -ForegroundColor Green
