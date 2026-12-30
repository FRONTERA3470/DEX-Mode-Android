$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$sdk = "$env:LOCALAPPDATA\Android\Sdk"
$bt = "$sdk\build-tools\36.0.0"
$androidJar = "$sdk\platforms\android-36\android.jar"
$jdkBin = 'C:\Program Files\Eclipse Adoptium\jdk-17.0.21.10002-hotspot\bin'

$aapt2 = "$bt\aapt2.exe"
$d8 = "$bt\d8.bat"
$zipalign = "$bt\zipalign.exe"
$apksigner = "$bt\apksigner.bat"
$javac = "$jdkBin\javac.exe"
$keytool = "$jdkBin\keytool.exe"

$env:JAVA_HOME = 'C:\Program Files\Eclipse Adoptium\jdk-17.0.21.10002-hotspot'
$env:PATH = "$jdkBin;$env:PATH"

$build = Join-Path $root 'build'
$gen = Join-Path $build 'gen'
$obj = Join-Path $build 'obj'
$dex = Join-Path $build 'dex'
$resCompiled = Join-Path $build 'res.zip'
if (Test-Path $build) { Remove-Item -Recurse -Force $build }
New-Item -ItemType Directory -Force -Path $gen, $obj, $dex | Out-Null

Write-Host "[1/6] Compiling resources with aapt2..."
& $aapt2 compile --dir "$root\res" -o $resCompiled
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

Write-Host "[2/6] Linking manifest & generating R.java..."
$unsignedApk = Join-Path $build 'unsigned.apk'
& $aapt2 link -o $unsignedApk -I $androidJar --manifest "$root\AndroidManifest.xml" --java $gen $resCompiled --auto-add-overlay
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

Write-Host "[3/6] Compiling Java sources (JDK 17 -> Java 11 bytecode)..."
$javaFiles = @(Get-ChildItem -Recurse "$root\src", $gen -Filter '*.java' | ForEach-Object { $_.FullName })
& $javac -encoding UTF-8 -source 11 -target 11 -classpath $androidJar -d $obj @javaFiles
if ($LASTEXITCODE -ne 0) { throw "javac failed" }

Write-Host "[4/6] Dexing bytecode with d8..."
$classFiles = @(Get-ChildItem -Recurse $obj -Filter '*.class' | ForEach-Object { $_.FullName })
& $d8 --lib $androidJar --min-api 29 --output $dex @classFiles
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }

Write-Host "[5/6] Packaging classes.dex & zipaligning..."
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($unsignedApk, [System.IO.Compression.ZipArchiveMode]::Update)
$dexFile = Join-Path $dex 'classes.dex'
[System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $dexFile, 'classes.dex') | Out-Null
$zip.Dispose()

$alignedApk = Join-Path $build 'aligned.apk'
& $zipalign -f -p 4 $unsignedApk $alignedApk
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }

Write-Host "[6/6] Signing APK with local debug keystore..."
$ks = Join-Path $root 'locallink.keystore'
if (-not (Test-Path $ks)) {
    & $keytool -genkeypair -v -keystore $ks -storepass locallink -alias locallink -keypass locallink -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=LocalLink,O=Local,C=US" | Out-Null
}
$finalApk = Join-Path $build 'LocalLink.apk'
& $apksigner sign --ks $ks --ks-pass pass:locallink --key-pass pass:locallink --out $finalApk $alignedApk
if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }

Remove-Item $unsignedApk, $alignedApk -Force
$sizeKB = [math]::Round((Get-Item $finalApk).Length / 1KB, 1)
Write-Host "BUILD SUCCESS: $finalApk ($sizeKB KB)"
