$ErrorActionPreference = 'Stop'
$NativeDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RootDir = Split-Path -Parent $NativeDir
$StageDir = Join-Path $RootDir 'dist-native\stage'
$WvDir = Join-Path $NativeDir 'webview2'
$Csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null

Write-Host "==> Compiling HydraCloud.exe (.NET 4.8 + WebView2 x64)..." -ForegroundColor Cyan
$outExe = Join-Path $StageDir 'HydraCloud.exe'
$icoPath = Join-Path $RootDir 'assets\icon.ico'

$cscArgs = @(
    '/nologo',
    '/target:winexe',
    '/platform:x64',
    '/optimize+',
    "/win32icon:$icoPath",
    "/out:$outExe",
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Management.dll',
    '/reference:System.Net.Http.dll',
    '/reference:System.IO.Compression.dll',
    '/reference:System.IO.Compression.FileSystem.dll',
    '/reference:System.Web.Extensions.dll',
    "/reference:$WvDir\Microsoft.Web.WebView2.Core.dll",
    "/reference:$WvDir\Microsoft.Web.WebView2.WinForms.dll",
    (Join-Path $NativeDir 'HydraDbReader.cs'),
    (Join-Path $NativeDir 'CloudBackend.cs'),
    (Join-Path $NativeDir 'HttpServer.cs'),
    (Join-Path $NativeDir 'Program.cs')
)

& $Csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed with exit code $LASTEXITCODE" }

Write-Host "==> Staging runtime files..." -ForegroundColor Cyan
Copy-Item "$WvDir\Microsoft.Web.WebView2.Core.dll" $StageDir -Force
Copy-Item "$WvDir\Microsoft.Web.WebView2.WinForms.dll" $StageDir -Force
Copy-Item "$WvDir\WebView2Loader.dll" $StageDir -Force
Copy-Item (Join-Path $RootDir 'ui') (Join-Path $StageDir 'ui') -Recurse -Force
Copy-Item (Join-Path $RootDir 'assets') (Join-Path $StageDir 'assets') -Recurse -Force
Copy-Item (Join-Path $RootDir 'icon-cache.json') $StageDir -Force

$makensis = Get-ChildItem "$env:LOCALAPPDATA\electron-builder\Cache\nsis" -Filter 'makensis.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $makensis) { throw "makensis.exe not found in electron-builder cache." }

Write-Host "==> Building NSIS installer with $makensis..." -ForegroundColor Cyan
& $makensis (Join-Path $NativeDir 'installer.nsi')
if ($LASTEXITCODE -ne 0) { throw "NSIS build failed with exit code $LASTEXITCODE" }

$installer = Get-Item (Join-Path $RootDir 'dist-native\Hydra-Cloud-Setup-2.1.1.exe')
Write-Host ""
Write-Host ("SUCCESS: $($installer.Name) -> " + [Math]::Round($installer.Length / 1MB, 2) + " MB (" + [Math]::Round($installer.Length / 1KB, 0) + " KB)") -ForegroundColor Green
