[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$NumericVersion = "",
    [string]$SourceRevisionId = "",
    [switch]$IncludeSourceRevisionInInfo = $false,
    [switch]$SkipTests = $false,
    [switch]$DownloadCore = $false,
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot "release"
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    [xml]$props = Get-Content $propsPath -Raw
    $Version = $props.Project.PropertyGroup.VersionPrefix.Trim()
}

if ([string]::IsNullOrWhiteSpace($NumericVersion)) {
    $baseParts = ($Version -split '[-+]')[0].Split('.')
    $major = if ($baseParts.Length -ge 1) { [int]$baseParts[0] } else { 1 }
    $minor = if ($baseParts.Length -ge 2) { [int]$baseParts[1] } else { 0 }
    $patch = if ($baseParts.Length -ge 3) { [int]$baseParts[2] } else { 0 }
    $NumericVersion = "$major.$minor.$patch.0"
}

Write-Host "==> Building AsyaWave $Version (Numeric: $NumericVersion)" -ForegroundColor Cyan

# Ensure bundled mihomo.exe exists
$CoreDir = Join-Path $RepoRoot "src\AsyaWave.Desktop\core"
$CoreExe = Join-Path $CoreDir "mihomo.exe"
if ($DownloadCore -or -not (Test-Path $CoreExe)) {
    $mihomoVersion = (Get-Content (Join-Path $RepoRoot "mihomo.version") -Raw).Trim()
    $zipName = "mihomo-windows-amd64-$mihomoVersion.zip"
    $downloadUrl = "https://github.com/MetaCubeX/mihomo/releases/download/$mihomoVersion/$zipName"
    $tempCoreDir = Join-Path $OutputDir "_tmp_core"
    New-Item -ItemType Directory -Force -Path $tempCoreDir | Out-Null
    New-Item -ItemType Directory -Force -Path $CoreDir | Out-Null
    $zipPath = Join-Path $tempCoreDir $zipName

    Write-Host "==> Downloading Mihomo $mihomoVersion from $downloadUrl" -ForegroundColor Cyan
    Invoke-WebRequest -Uri $downloadUrl -OutFile $zipPath -UseBasicParsing
    Expand-Archive -Path $zipPath -DestinationPath $tempCoreDir -Force
    $extractedExe = Get-ChildItem -Path $tempCoreDir -Filter "*.exe" -Recurse | Select-Object -First 1
    if (-not $extractedExe) {
        throw "Failed to locate mihomo executable inside $zipName"
    }
    Copy-Item -Path $extractedExe.FullName -Destination $CoreExe -Force
    Remove-Item -Path $tempCoreDir -Recurse -Force
}

if (-not (Test-Path $CoreExe)) {
    throw "Missing mihomo.exe at $CoreExe"
}

if (-not $SkipTests) {
    Write-Host "==> Running tests..." -ForegroundColor Cyan
    dotnet test (Join-Path $RepoRoot "AsyaWave.sln") -c Release /p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed" }
}

$PublishDir = Join-Path $OutputDir "AsyaWave-$Version-win-x64"
$ServiceOutDir = Join-Path $PublishDir "service"

if (Test-Path $PublishDir) {
    Remove-Item -Path $PublishDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null
New-Item -ItemType Directory -Force -Path $ServiceOutDir | Out-Null

$MsBuildArgs = @(
    "-p:Version=$Version",
    "-p:AssemblyVersion=$NumericVersion",
    "-p:FileVersion=$NumericVersion",
    "-p:NuGetAudit=false",
    "-p:IncludeSourceRevisionInInformationalVersion=$($IncludeSourceRevisionInInfo.ToString().ToLowerInvariant())"
)
if (-not [string]::IsNullOrWhiteSpace($SourceRevisionId)) {
    $MsBuildArgs += "-p:SourceRevisionId=$SourceRevisionId"
}

Write-Host "==> Publishing AsyaWave.Service (win-x64 self-contained single-file)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\AsyaWave.Service\AsyaWave.Service.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false `
    @MsBuildArgs `
    -o $ServiceOutDir
if ($LASTEXITCODE -ne 0) { throw "AsyaWave.Service publish failed" }

Write-Host "==> Publishing AsyaWave.Desktop (win-x64 self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\AsyaWave.Desktop\AsyaWave.Desktop.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:DebugType=none -p:DebugSymbols=false `
    @MsBuildArgs `
    -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "AsyaWave.Desktop publish failed" }

# Ensure single-file self-contained service is not shadowed by stale framework-dependent files
Get-ChildItem -Path $ServiceOutDir -Include "*.dll","*.pdb","*.runtimeconfig.json","*.deps.json" -File -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem -Path $PublishDir -Filter "*.pdb" -File -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

# Verify core/mihomo.exe and service/AsyaWave.Service.exe are in place
if (-not (Test-Path (Join-Path $PublishDir "core\mihomo.exe"))) {
    New-Item -ItemType Directory -Force -Path (Join-Path $PublishDir "core") | Out-Null
    Copy-Item -Path $CoreExe -Destination (Join-Path $PublishDir "core\mihomo.exe") -Force
}
if (-not (Test-Path (Join-Path $ServiceOutDir "AsyaWave.Service.exe"))) {
    throw "AsyaWave.Service.exe missing in $ServiceOutDir"
}

# Create portable ZIP
$ZipFileName = "AsyaWave-$Version-win-x64.zip"
$ZipPath = Join-Path $OutputDir $ZipFileName
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
Write-Host "==> Creating portable archive $ZipFileName..." -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $PublishDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal

# Locate Inno Setup compiler
$IsccCandidates = @(
    (Get-Command "iscc" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$IsccExe = $IsccCandidates | Select-Object -First 1
if (-not $IsccExe) {
    throw "Inno Setup 6 (ISCC.exe) not found."
}

$InstallerBase = "AsyaWave-Setup-$Version-win-x64"
$InstallerPath = Join-Path $OutputDir "$InstallerBase.exe"
if (Test-Path $InstallerPath) { Remove-Item $InstallerPath -Force }

Write-Host "==> Compiling Inno Setup installer $InstallerBase.exe..." -ForegroundColor Cyan
& $IsccExe `
    "/DMyAppVersion=$Version" `
    "/DMyAppNumericVersion=$NumericVersion" `
    "/DPublishDir=$PublishDir" `
    "/DOutputDir=$OutputDir" `
    "/DOutputBaseFilename=$InstallerBase" `
    (Join-Path $RepoRoot "packaging\AsyaWave.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }

Write-Host ""
Write-Host "==> Release artifacts ready:" -ForegroundColor Green
Get-Item $InstallerPath, $ZipPath | ForEach-Object {
    $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ("  {0}  ({1:N1} MB)  SHA256: {2}" -f $_.Name, ($_.Length / 1MB), $hash)
}
