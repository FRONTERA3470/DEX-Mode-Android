# Builds standalone LocalLinkSetup.exe (DO NOT run until ready to build!)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$instDir = Join-Path $root 'installer'
$distDir = Join-Path $instDir 'dist'
$stage = Join-Path $instDir 'stage'

Write-Host "[1/4] Building Android APK v1.2.0..."
powershell -ExecutionPolicy Bypass -File (Join-Path $root 'android\build.ps1')

Write-Host "[2/4] Publishing self-contained LocalLink Desktop (win-x64)..."
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force -Path $stage, $distDir | Out-Null
dotnet publish (Join-Path $root 'desktop\LocalLink.Desktop.csproj') -c Release -r win-x64 --self-contained true -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Prefer Inno Setup if installed
$iscc = @('C:\Program Files (x86)\Inno Setup 6\ISCC.exe', 'C:\Program Files\Inno Setup 6\ISCC.exe') | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    Write-Host "[3/4] Inno Setup found — compiling installer..."
    & $iscc (Join-Path $instDir 'LocalLinkSetup.iss')
    exit $LASTEXITCODE
}

Write-Host "[3/4] Packing payload.zip (Desktop + scrcpy v5.2 + ZeroTier + Phone APK + icon)..."
Copy-Item -Recurse (Join-Path $root 'tools\scrcpy') (Join-Path $stage 'tools\scrcpy')
$ztTools = Join-Path $root 'tools\zerotier'
if (Test-Path $ztTools) {
    Copy-Item -Recurse $ztTools (Join-Path $stage 'tools\zerotier')
}
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'android\build'), (Join-Path $stage 'Assets') | Out-Null
Copy-Item (Join-Path $root 'android\build\LocalLink.apk') (Join-Path $stage 'android\build\LocalLink.apk')
Copy-Item (Join-Path $root 'desktop\Assets\locallink.ico') (Join-Path $stage 'Assets\locallink.ico')

$payloadZip = Join-Path $instDir 'payload.zip'
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
Compress-Archive -Path "$stage\*" -DestinationPath $payloadZip -CompressionLevel Optimal

Write-Host "[4/4] Compiling standalone single-file LocalLinkSetup.exe..."
dotnet publish (Join-Path $instDir 'LocalLinkInstaller.csproj') -c Release -o $distDir
if ($LASTEXITCODE -ne 0) { throw "installer publish failed" }

Remove-Item -Recurse -Force $stage, $payloadZip
Write-Host "INSTALLER READY: $(Join-Path $distDir 'LocalLinkSetup.exe')"
