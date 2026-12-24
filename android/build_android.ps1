param(
  [string]$Sdk = $env:ANDROID_HOME,
  [string]$Out = ""
)
# 需要：JDK (javac/keytool/jar，JAVA_HOME 或 PATH)、Android SDK cmdline-tools + platforms;android-34 + build-tools;34.0.0
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Split-Path -Parent $here
if (-not $Sdk) { throw "请通过 -Sdk 指定 Android SDK 目录（或设置 ANDROID_HOME）" }
$bt = Join-Path $Sdk 'build-tools\34.0.0'
$androidJar = Join-Path $Sdk 'platforms\android-34\android.jar'
$aapt2 = Join-Path $bt 'aapt2.exe'
$d8 = Join-Path $bt 'd8.bat'
$zipalign = Join-Path $bt 'zipalign.exe'
$apksigner = Join-Path $bt 'apksigner.bat'
$jdk = $env:JAVA_HOME
if (-not $jdk) { $jdk = Split-Path -Parent (Split-Path -Parent (Get-Command java.exe).Source) }
$javac = Join-Path $jdk 'bin\javac.exe'
$jar = Join-Path $jdk 'bin\jar.exe'
$keytool = Join-Path $jdk 'bin\keytool.exe'
foreach ($f in $aapt2, $d8, $zipalign, $apksigner, $androidJar, $javac, $jar, $keytool) {
  if (-not (Test-Path $f)) { throw "缺少工具: $f" }
}
if (-not $Out) { $Out = Join-Path $proj 'dist\燕云帧率延迟小助手-android-v1.2.apk' }

$b = Join-Path $here 'build'
if (Test-Path $b) { Remove-Item $b -Recurse -Force }
New-Item -ItemType Directory -Path $b -Force | Out-Null

Write-Host '[1/7] aapt2 compile res'
& $aapt2 compile --dir (Join-Path $here 'res') -o (Join-Path $b 'res.zip')
if ($LASTEXITCODE -ne 0) { throw 'aapt2 compile failed' }

Write-Host '[2/7] aapt2 link'
& $aapt2 link -o (Join-Path $b 'unsigned.apk') -I $androidJar --manifest (Join-Path $here 'AndroidManifest.xml') `
  -A (Join-Path $here 'assets') (Join-Path $b 'res.zip') --java (Join-Path $b 'gen') `
  --min-sdk-version 24 --target-sdk-version 33 --version-code 3 --version-name 1.2 --auto-add-overlay
if ($LASTEXITCODE -ne 0) { throw 'aapt2 link failed' }

Write-Host '[3/7] javac'
$srcFiles = @(Get-ChildItem (Join-Path $here 'src') -Recurse -Filter *.java | ForEach-Object { $_.FullName })
$genFiles = @(Get-ChildItem (Join-Path $b 'gen') -Recurse -Filter *.java | ForEach-Object { $_.FullName })
New-Item -ItemType Directory -Path (Join-Path $b 'classes') -Force | Out-Null
& $javac -source 8 -target 8 -encoding UTF-8 -classpath $androidJar -d (Join-Path $b 'classes') ($srcFiles + $genFiles)
if ($LASTEXITCODE -ne 0) { throw 'javac failed' }

Write-Host '[4/7] d8 -> classes.dex'
& $jar cf (Join-Path $b 'classes.jar') -C (Join-Path $b 'classes') .
New-Item -ItemType Directory -Path (Join-Path $b 'dex') -Force | Out-Null
& $d8 --lib $androidJar --min-api 24 --output (Join-Path $b 'dex') (Join-Path $b 'classes.jar')
if ($LASTEXITCODE -ne 0) { throw 'd8 failed' }
Copy-Item (Join-Path $b 'unsigned.apk') (Join-Path $b 'unsigned_dex.apk')
& $jar uf (Join-Path $b 'unsigned_dex.apk') -C (Join-Path $b 'dex') classes.dex
if ($LASTEXITCODE -ne 0) { throw 'jar uf dex failed' }

Write-Host '[5/7] zipalign'
& $zipalign -f 4 (Join-Path $b 'unsigned_dex.apk') (Join-Path $b 'aligned.apk')
if ($LASTEXITCODE -ne 0) { throw 'zipalign failed' }

Write-Host '[6/7] keystore'
$ks = Join-Path $here 'yanyun-release.jks'
if (-not (Test-Path $ks)) {
  & $keytool -genkeypair -keystore $ks -alias yanyun -keyalg RSA -keysize 2048 -validity 10000 `
    -storepass yanyun123456 -keypass yanyun123456 -dname 'CN=YanYun Helper, OU=Personal, O=Personal, L=CN, ST=CN, C=CN'
  if ($LASTEXITCODE -ne 0) { throw 'keytool failed' }
}

Write-Host '[7/7] apksigner sign'
$outDir = Split-Path -Parent $Out
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
& $apksigner sign --ks $ks --ks-key-alias yanyun --ks-pass pass:yanyun123456 --key-pass pass:yanyun123456 --out $Out (Join-Path $b 'aligned.apk')
if ($LASTEXITCODE -ne 0) { throw 'apksigner failed' }
& $apksigner verify --print-certs $Out
Write-Host ("BUILT: " + $Out + "  " + (Get-Item $Out).Length + " bytes")
