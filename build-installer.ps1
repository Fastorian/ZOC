param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$Full,
    [bool]$EmbedWarp = $false
)

$ErrorActionPreference = "Stop"

$SelfContained = $Full.IsPresent
$root = $PSScriptRoot
$dist = Join-Path $root "dist\ZOC"
$project = Join-Path $root "src\Zoc.App\Zoc.App.csproj"
$outputBase = if ($SelfContained) { "ZOC-Setup" } else { "ZOC-Setup-compact" }

if (Test-Path $dist) {
    Remove-Item $dist -Recurse -Force
}
New-Item -ItemType Directory -Force $dist | Out-Null

$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $dotnet = "dotnet"
}

$selfContainedArg = $SelfContained.ToString().ToLowerInvariant()
$compressionArg = if ($SelfContained) { "true" } else { "false" }
$embedTgArg = "true"
$label = if ($SelfContained) { "self-contained" } else { "framework-dependent" }

Write-Host "Publishing ZOC as single-file ($Runtime, $label)..." -ForegroundColor Cyan
& $dotnet build-server shutdown | Out-Null
Get-ChildItem (Join-Path $root "publish") -Force |
    Where-Object { $_.Name -in @("data", "tools", "TgWsProxyConsole.exe") } |
    ForEach-Object {
        try { Remove-Item $_.FullName -Recurse -Force -ErrorAction Stop } catch { }
    }

& $dotnet publish $project `
    -c $Configuration `
    -r $Runtime `
    --self-contained $selfContainedArg `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=$compressionArg `
    -p:EmbedTgProxy=$embedTgArg `
    -p:EmbedWarp=$($EmbedWarp.ToString().ToLowerInvariant()) `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $dist

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Нативные пакеты (например, SkiaSharp) могут класть .pdb в папку публикации — не тащим их в установщик.
Get-ChildItem $dist -Filter "*.pdb" -File -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

# Портативный exe: framework-dependent + встроенный TgWsProxyConsole.
if ($SelfContained) {
    $portableDir = Join-Path $root "dist\portable"
    if (Test-Path $portableDir) {
        Remove-Item $portableDir -Recurse -Force
    }
    Write-Host "Publishing portable framework-dependent ZOC.exe..." -ForegroundColor Cyan
    & $dotnet publish $project `
        -c $Configuration `
        -r $Runtime `
        --self-contained false `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=false `
        -p:EmbedTgProxy=true `
        -p:EmbedWarp=$($EmbedWarp.ToString().ToLowerInvariant()) `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $portableDir
    if ($LASTEXITCODE -ne 0) {
        throw "portable dotnet publish failed with exit code $LASTEXITCODE"
    }
    Get-ChildItem $portableDir -Filter "*.pdb" -File -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force
    Copy-Item (Join-Path $portableDir "ZOC.exe") (Join-Path $root "publish\ZOC.exe") -Force
}

Copy-Item (Join-Path $root "README.md") (Join-Path $dist "README.md") -Force
Copy-Item (Join-Path $root "LICENSE") (Join-Path $dist "LICENSE") -Force

$iscc = Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $iscc)) {
    $iscc = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
}
if (-not (Test-Path $iscc)) {
    throw "Inno Setup compiler (ISCC.exe) was not found."
}

# 1. Классический тихий установщик Inno Setup (встраивается внутрь WPF-оболочки).
$innerDir = Join-Path $root "artifacts\inner"
if (Test-Path $innerDir) {
    Remove-Item $innerDir -Recurse -Force
}
New-Item -ItemType Directory -Force $innerDir | Out-Null

$innerBase = "ZOC-Setup-inner"
Write-Host "Building inner installer ($innerBase)..." -ForegroundColor Cyan
$isccArgs = @("/DOutputBase=$innerBase", "/DSetupOutputDir=$innerDir")
if ($SelfContained) {
    $isccArgs += "/DSelfContained=1"
}
& $iscc @isccArgs (Join-Path $PSScriptRoot "installer\ZocSetup.iss")
if ($LASTEXITCODE -ne 0) {
    throw "ISCC failed with exit code $LASTEXITCODE"
}

$innerSetup = Join-Path $innerDir ($innerBase + ".exe")
if (-not (Test-Path $innerSetup)) {
    throw "Inner installer was not created: $innerSetup"
}

# 2. WPF-оболочка установщика (self-contained single-file, со встроенным inner setup).
$installerProject = Join-Path $root "src\Zoc.Installer\Zoc.Installer.csproj"
$wrapperOut = Join-Path $root "artifacts\installer"
if (Test-Path $wrapperOut) {
    Remove-Item $wrapperOut -Recurse -Force
}

$payloadBytes = (Get-Item (Join-Path $dist "ZOC.exe")).Length
Write-Host "Publishing WPF installer wrapper (self-contained single-file)..." -ForegroundColor Cyan
& $dotnet publish $installerProject `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:InnerSetupPath="$innerSetup" `
    -p:InnerPayloadBytes="$payloadBytes" `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $wrapperOut

if ($LASTEXITCODE -ne 0) {
    throw "Installer wrapper publish failed with exit code $LASTEXITCODE"
}

$wrapperExe = Join-Path $wrapperOut "ZOC-Setup.exe"
if (-not (Test-Path $wrapperExe)) {
    throw "Installer wrapper was not created: $wrapperExe"
}

$setup = Join-Path $root ("publish\" + $outputBase + ".exe")
Copy-Item $wrapperExe $setup -Force

Get-Item $setup | Select-Object FullName, Length, LastWriteTime | Format-List
Get-Item (Join-Path $dist "ZOC.exe") | Select-Object FullName, Length, LastWriteTime | Format-List

& (Join-Path $PSScriptRoot "hash-publish.ps1")
