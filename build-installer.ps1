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

# Портативный exe = та же self-contained сборка (TgWsProxyConsole внутри).
if ($SelfContained) {
    Copy-Item (Join-Path $dist "ZOC.exe") (Join-Path $root "publish\ZOC.exe") -Force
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

Write-Host "Building installer ($outputBase)..." -ForegroundColor Cyan
$isccArgs = @("/DOutputBase=$outputBase")
if ($SelfContained) {
    $isccArgs += "/DSelfContained=1"
}
& $iscc @isccArgs (Join-Path $PSScriptRoot "installer\ZocSetup.iss")
if ($LASTEXITCODE -ne 0) {
    throw "ISCC failed with exit code $LASTEXITCODE"
}

$setup = Join-Path $root ("publish\" + $outputBase + ".exe")
Get-Item $setup | Select-Object FullName, Length, LastWriteTime | Format-List
Get-Item (Join-Path $dist "ZOC.exe") | Select-Object FullName, Length, LastWriteTime | Format-List

& (Join-Path $PSScriptRoot "hash-publish.ps1")
