[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Kind,
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$NumericVersion,
    [Parameter(Mandatory = $true)][string]$CommitCount,
    [Parameter(Mandatory = $true)][string]$ShortSha,
    [Parameter(Mandatory = $true)][string]$Repository,
    [string]$DistDir = "dist",
    [string]$OutFile = "release_body.md"
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

$mihomoVer = (Get-Content (Join-Path $RepoRoot "mihomo.version") -Raw).Trim()
$setupFile = Get-Item (Join-Path $RepoRoot "release\AsyaWave-Setup-$Version-win-x64.exe")
$zipFile = Get-Item (Join-Path $RepoRoot "release\AsyaWave-$Version-win-x64.zip")

Copy-Item $setupFile.FullName $DistDir -Force
Copy-Item $zipFile.FullName $DistDir -Force

$checksumLines = @()
foreach ($f in @($setupFile, $zipFile)) {
    $hash = (Get-FileHash $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines += "$hash  $($f.Name)"
}
Set-Content -Path (Join-Path $DistDir "SHA256SUMS.txt") -Value $checksumLines -Encoding UTF8

$bt = '`'
$recentCommits = git log -n 10 --pretty=format:"- ${bt}%h${bt} %s (%an)"

$notes = @()
if ($Kind -eq "preview") {
    $notes += "> **Preview 自动构建版（跟随 ${bt}main${bt} 每次提交自动递增版本号）**"
    $notes += "> 稳定正式版请前往 [Latest Release](https://github.com/$Repository/releases/latest) 下载。"
    $notes += ""
    $notes += "- **版本号**: ${bt}$Version${bt} (FileVersion ${bt}$NumericVersion${bt})"
    $notes += "- **提交计数**: ${bt}#$CommitCount${bt} (${bt}$ShortSha${bt})"
    $notes += "- **内置内核**: Mihomo ${bt}$mihomoVer${bt}"
} else {
    $notes += "## AsyaWave $Version 正式版"
    $notes += ""
    $notes += "- **版本号**: ${bt}$Version${bt}"
    $notes += "- **内置内核**: Mihomo ${bt}$mihomoVer${bt}"
}

$notes += ""
$notes += "### 产物说明"
$notes += "- ${bt}$($setupFile.Name)${bt}：Windows x64 正式安装包（推荐，内置 .NET 运行时、Mihomo 内核与 TUN 后台服务组件）"
$notes += "- ${bt}$($zipFile.Name)${bt}：Windows x64 绿色免安装压缩包"
$notes += "- ${bt}SHA256SUMS.txt${bt}：安装包与压缩包 SHA-256 校验值"
$notes += ""
$notes += "### 最近提交"
$notes += $recentCommits

Set-Content -Path $OutFile -Value $notes -Encoding UTF8
Write-Host "Wrote release notes to $OutFile"
