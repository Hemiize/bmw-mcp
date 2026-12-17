# Installs dist\relay-app\bmw-relay.apk on the phone with adb (USB debugging or Wireless debugging enabled).
# The K+DCAN cable needs the phone's only USB-C port, so for logs while the cable is attached use Wireless debugging:
#   adb pair <ip>:<pair-port>   then   adb connect <ip>:<port>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$androidRoot = if ($env:BMW_ANDROID_ROOT) { $env:BMW_ANDROID_ROOT } else { 'C:\Claude\tools\android' }
$adb = Join-Path $androidRoot 'sdk\platform-tools\adb.exe'
$apk = Join-Path $root 'dist\relay-app\bmw-relay.apk'
if (-not (Test-Path $apk)) { throw "Build first: scripts\publish.ps1 ($apk missing)" }
& $adb devices -l
$serial = $args | Select-Object -First 1
$target = if ($serial) { @('-s', $serial) } else { @() }
& $adb @target install -r $apk
if ($LASTEXITCODE) { throw 'adb install failed' }
# monkey prints its arguments on stderr, which Windows PowerShell would turn into a terminating error here.
$ErrorActionPreference = 'Continue'
& $adb @target shell monkey -p com.bmwmcp.relay -c android.intent.category.LAUNCHER 1 2>&1 | Out-Null
Write-Host 'Installed and started BMW Relay. Log: adb logcat -s BmwRelay' -ForegroundColor Green
