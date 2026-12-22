# Builds bin\PhoneCorner.exe with the C# compiler that ships with Windows (.NET Framework 4.8).
# No SDK, NuGet or Visual Studio needed.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc (.NET Framework 4.x missing?)" }

$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null

# Stop a running copy so the exe can be overwritten.
Get-Process PhoneCorner -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

$sources = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }
$refs = 'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll',
        'System.Web.Extensions.dll', 'System.Security.dll'

# WebView2 (PicoKVM mode): Microsoft's SDK assemblies, kept in lib\webview2 and copied next to the exe.
$wv2 = Join-Path $root 'lib\webview2'
$wv2Refs = 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll' | ForEach-Object { Join-Path $wv2 $_ }

$cscArgs = @('/nologo', '/target:winexe', '/optimize+', '/platform:anycpu', '/nowarn:1607',
             "/out:$(Join-Path $bin 'PhoneCorner.exe')",
             "/win32manifest:$(Join-Path $root 'src\app.manifest')") +
           ($refs | ForEach-Object { "/r:$_" }) + ($wv2Refs | ForEach-Object { "/r:$_" }) + $sources

& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Copy-Item (Join-Path $wv2 '*.dll') $bin -Force
Write-Host "Built $(Join-Path $bin 'PhoneCorner.exe')"
