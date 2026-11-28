<#
.SYNOPSIS
  把便携 zip 切成分卷（默认 19 MB），生成 join.cmd（来自 join.cmd.template：CRLF、纯 ASCII、检查分卷、copy /b /y 合并、certutil SHA256 校验、结尾 pause）与 SHA256SUMS.txt。
.EXAMPLE
  .\build\split-package.ps1 -Zip out\CDriveMigrator-0.1.9-win-x64-portable.zip -OutDir out\split-0.1.9
#>
param(
    [Parameter(Mandatory)][string]$Zip,
    [Parameter(Mandatory)][string]$OutDir,
    [int]$PartMB = 19
)
$ErrorActionPreference = "Stop"
$name = Split-Path $Zip -Leaf
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
New-Item -ItemType Directory -Path $OutDir | Out-Null
$partSize = $PartMB * 1000000   # 十进制 MB（19,000,000 字节），与聊天软件的上限口径一致
$buf = New-Object byte[] $partSize
$in = [IO.File]::OpenRead((Resolve-Path $Zip))
$suffixes = @()
try {
    $i = 1
    while (($n = $in.Read($buf, 0, $partSize)) -gt 0) {
        $s = "{0:D3}" -f $i
        $out = [IO.File]::Create((Join-Path $OutDir "$name.$s"))
        try { $out.Write($buf, 0, $n) } finally { $out.Dispose() }
        $suffixes += $s; $i++
    }
} finally { $in.Dispose() }
$hash = (Get-FileHash $Zip -Algorithm SHA256).Hash.ToLower()
$copyArgs = ($suffixes | ForEach-Object { "`"%OUT%.$_`"" }) -join " + "
$t = [IO.File]::ReadAllText((Join-Path $PSScriptRoot "join.cmd.template"), [Text.Encoding]::ASCII) -replace "`r`n", "`n"
$t = $t.Replace("@OUT@", $name).Replace("@EXPECT@", $hash).Replace("@SUFFIXES@", ($suffixes -join " ")).Replace("@COUNT@", "$($suffixes.Count)").Replace("@COPY_ARGS@", $copyArgs)
[IO.File]::WriteAllText((Join-Path $OutDir "join.cmd"), ($t -replace "`n", "`r`n"), [Text.Encoding]::ASCII)
$lines = @("$hash  $name") + ($suffixes | ForEach-Object { "$((Get-FileHash (Join-Path $OutDir "$name.$_") -Algorithm SHA256).Hash.ToLower())  $name.$_" })
[IO.File]::WriteAllText((Join-Path $OutDir "SHA256SUMS.txt"), (($lines -join "`n") + "`n"), [Text.Encoding]::ASCII)
Write-Host "分卷完成：$($suffixes.Count) 卷，SHA256 $hash" -ForegroundColor Green
