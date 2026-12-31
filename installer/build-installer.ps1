param(
    [string]$Version = "1.1.0",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = Split-Path -Parent $scriptDir
$appProj = Join-Path $rootDir "src\ArchNativeViewer.App\ArchNativeViewer.App.csproj"
$stageDir = Join-Path $scriptDir "staging\app"
$iscc = Join-Path $scriptDir ".tools\inno\tools\ISCC.exe"
$issPath = Join-Path $scriptDir "ArchNativeViewer.iss"

if (-not (Test-Path $iscc)) {
    throw "ISCC.exe not found at $iscc. Download Tools.InnoSetup into installer\.tools\inno first."
}

if (-not $SkipPublish) {
    Write-Host "[1/2] Publishing Release win-x64 self-contained payload..." -ForegroundColor Cyan
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    dotnet publish $appProj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false `
        -p:Version=$Version -p:AssemblyVersion="$Version.0" -p:FileVersion="$Version.0" `
        -o $stageDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}

# Ensure UTF-8 BOM on .iss so Inno Setup renders Simplified Chinese cleanly
$issText = [System.IO.File]::ReadAllText($issPath, [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText($issPath, $issText, [System.Text.UTF8Encoding]::new($true))

Write-Host "[2/2] Compiling Inno Setup installer..." -ForegroundColor Cyan
& $iscc "/DMyAppVersion=$Version" $issPath
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$outExe = Join-Path $rootDir "release\ArchNativeViewer_Setup_v${Version}_x64.exe"
$fi = Get-Item $outExe
$sha = (Get-FileHash $outExe -Algorithm SHA256).Hash
Write-Host ""
Write-Host "Build succeeded!" -ForegroundColor Green
Write-Host ("  Installer : {0}" -f $fi.FullName)
Write-Host ("  Size      : {0:N2} MB ({1:N0} bytes)" -f ($fi.Length / 1MB), $fi.Length)
Write-Host ("  SHA256    : {0}" -f $sha)
