$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src  = Join-Path $root 'src'
$csc  = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$wv   = 'D:\天书'

# 1) 依赖复制到成品目录（已存在且大小一致就跳过，被占用时只警告）
foreach($f in 'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll'){
  $from = Join-Path $wv $f
  $dest = Join-Path $root $f
  if(-not (Test-Path -LiteralPath $from)){ throw "缺少依赖：$from" }
  if((Test-Path -LiteralPath $dest) -and ((Get-Item -LiteralPath $dest).Length -eq (Get-Item -LiteralPath $from).Length)){ continue }
  try { Copy-Item -LiteralPath $from -Destination $dest -Force } catch { "warn: 依赖被占用，跳过复制 $f" }
}

function Build-Exe([string]$outPath, [string]$manifest, [string[]]$defines = @()){
  $outDir = Split-Path -Parent $outPath
  if(-not (Test-Path -LiteralPath $outDir)){ New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
  $sources = @(Get-ChildItem (Join-Path $src '*.cs') | ForEach-Object { $_.FullName })
  $argList = @(
    '/nologo','/target:winexe','/platform:x64','/optimize+','/codepage:65001',
    ('/out:' + $outPath),
    '/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll',
    ('/r:' + (Join-Path $wv 'Microsoft.Web.WebView2.Core.dll')),
    ('/r:' + (Join-Path $wv 'Microsoft.Web.WebView2.WinForms.dll')),
    ('/win32manifest:' + (Join-Path $root $manifest)),
    ('/resource:' + (Join-Path $wv 'Microsoft.Web.WebView2.Core.dll') + ',res.Microsoft.Web.WebView2.Core.dll'),
    ('/resource:' + (Join-Path $wv 'Microsoft.Web.WebView2.WinForms.dll') + ',res.Microsoft.Web.WebView2.WinForms.dll'),
    ('/resource:' + (Join-Path $wv 'WebView2Loader.dll') + ',res.WebView2Loader.dll'),
    ('/resource:' + (Join-Path $root 'ui\index.html') + ',res.ui.index.html'),
    ('/resource:' + (Join-Path $root 'app.ico') + ',res.app.ico')
  )
  foreach($d in $defines){ $argList += ('/define:' + $d) }
  $argList += $sources
  $o = & $csc @argList 2>&1 | Out-String
  if($LASTEXITCODE -ne 0){ throw ("csc failed:`n" + $o) }
  if($o.Trim().Length -gt 0){ "csc: $($o.Trim())" }
  "built: $outPath  $((Get-Item -LiteralPath $outPath).Length) bytes"
}

# 2) 正式版（requireAdministrator）
$mainExe = Join-Path $root '燕云帧率延迟小助手.exe'
$locked = $false
if(-not (Test-Path -LiteralPath $mainExe)){ $locked = $false }
else { try { $fs = [IO.File]::Open($mainExe,'Open','ReadWrite','None'); $fs.Close() } catch { $locked = $true } }
if($locked){
  $alt = Join-Path $root '燕云帧率延迟小助手_新.exe'
  "主 exe 被占用（程序正在运行？），改输出到 $alt"
  if(Test-Path -LiteralPath $alt){ try { Remove-Item -LiteralPath $alt -Force } catch {} }
  Build-Exe $alt 'app.manifest'
} else { Build-Exe $mainExe 'app.manifest' }

# 3) 测试版（asInvoker，免 UAC，用于界面自测）
$testDir = Join-Path $env:TEMP 'lr_test'
if(-not (Test-Path -LiteralPath $testDir)){ New-Item -ItemType Directory -Path $testDir -Force | Out-Null }
Build-Exe (Join-Path $testDir '燕云帧率延迟小助手_test.exe') 'app.test.manifest' @('TESTBUILD')
foreach($f in 'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll'){
  $srcDll = Join-Path $wv $f
  $dstDll = Join-Path $testDir $f
  if((Test-Path -LiteralPath $dstDll) -and ((Get-Item -LiteralPath $dstDll).Length -eq (Get-Item -LiteralPath $srcDll).Length)){ continue }
  try { Copy-Item -LiteralPath $srcDll -Destination $dstDll -Force } catch { "warn: 测试版依赖被占用，跳过复制 $f" }
}
if(Test-Path -LiteralPath (Join-Path $root 'ui')){
  $tui = Join-Path $testDir 'ui'
  if(-not (Test-Path -LiteralPath $tui)){ New-Item -ItemType Directory -Path $tui -Force | Out-Null }
  Copy-Item -Path (Join-Path $root 'ui\*') -Destination $tui -Recurse -Force
}
if(Test-Path -LiteralPath (Join-Path $root 'app.ico')){ Copy-Item -LiteralPath (Join-Path $root 'app.ico') -Destination $testDir -Force }
"test dir: $testDir"
