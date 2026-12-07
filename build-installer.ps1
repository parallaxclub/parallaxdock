# Builds Parallax Dock and packs it into an installer (dist\ParallaxDock-Setup.exe)
# Run via build-installer.cmd (double click).

$ErrorActionPreference = 'Stop'
Set-Location -Path $PSScriptRoot

function Step($text) { Write-Host ""; Write-Host "==> $text" -ForegroundColor Cyan }

# ---- 1. .NET SDK -------------------------------------------------------
Step "Checking .NET SDK"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET SDK 8 is not installed. Get it from https://dotnet.microsoft.com/download"
}
dotnet --version

# ---- 2. Publish (self-contained, so no .NET install needed on target PC)
Step "Publishing the app (first run downloads packages, can take a few minutes)"
if (Test-Path "$PSScriptRoot\publish") { Remove-Item "$PSScriptRoot\publish" -Recurse -Force }

$common = @(
    'publish', 'ParallaxDock.csproj',
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    '-o', "$PSScriptRoot\publish"
)

# ReadyToRun = faster start and less CPU spent on JIT. If it fails, retry without it.
& dotnet @common '-p:PublishReadyToRun=true'
if ($LASTEXITCODE -ne 0) {
    Write-Host "ReadyToRun publish failed, retrying without it..." -ForegroundColor Yellow
    if (Test-Path "$PSScriptRoot\publish") { Remove-Item "$PSScriptRoot\publish" -Recurse -Force }
    & dotnet @common
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (see messages above)" }
}

if (-not (Test-Path "$PSScriptRoot\publish\ParallaxDock.exe")) { throw "publish\ParallaxDock.exe was not produced" }

# ---- 3. Inno Setup -----------------------------------------------------
function Find-Iscc {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

Step "Looking for Inno Setup"
$iscc = Find-Iscc
if (-not $iscc) {
    Write-Host "Inno Setup not found, installing it with winget..." -ForegroundColor Yellow
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw "winget not found. Install Inno Setup 6 manually from https://jrsoftware.org/isdl.php and run this script again."
    }
    winget install -e --id JRSoftware.InnoSetup --silent --accept-package-agreements --accept-source-agreements
    $iscc = Find-Iscc
    if (-not $iscc) { throw "Inno Setup was installed but ISCC.exe was not found. Re-open the terminal and run again." }
}
Write-Host "Using: $iscc"

# ---- 4. Build the installer -------------------------------------------
Step "Building the installer"
# Версия берётся из ParallaxDock.csproj, чтобы установщик и программа не расходились
$version = ([xml](Get-Content "$PSScriptRoot\ParallaxDock.csproj")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { $version = "1.0.0" }
& $iscc "/DMyAppVersion=$version" "$PSScriptRoot\installer\ParallaxDock.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compile failed (see messages above)" }

$out = "$PSScriptRoot\dist\ParallaxDock-Setup.exe"
if (-not (Test-Path $out)) { throw "Installer was not produced" }

Step "Done"
Write-Host "Installer: $out" -ForegroundColor Green
Start-Process explorer.exe "/select,`"$out`""
