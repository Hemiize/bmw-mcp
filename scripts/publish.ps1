# Builds release versions of the MCP server and the PC relay host into dist\, then runs both test suites.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dn = Join-Path $PSScriptRoot 'dotnet.ps1'

$serverExe = Join-Path $root 'dist\server\bmw-mcp.exe'
$running = Get-Process bmw-mcp -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $serverExe }
if ($running) {
    Write-Host "dist\server is in use by a Claude session (bmw-mcp pid $($running.Id -join ', ')): close those sessions, then publish again. Testing the Release build from bin instead." -ForegroundColor Yellow
    & $dn build (Join-Path $root 'src\BmwMcp.Server\BmwMcp.Server.csproj') -c Release --nologo -v q
    if ($LASTEXITCODE) { throw 'server build failed' }
    $serverExe = (Get-ChildItem (Join-Path $root 'src\BmwMcp.Server\bin\Release') -Recurse -Filter bmw-mcp.exe | Select-Object -First 1).FullName
} else {
    & $dn publish (Join-Path $root 'src\BmwMcp.Server\BmwMcp.Server.csproj') -c Release -o (Join-Path $root 'dist\server') --nologo -v q
    if ($LASTEXITCODE) { throw 'server publish failed' }
}
& $dn publish (Join-Path $root 'src\BmwMcp.RelayHost\BmwMcp.RelayHost.csproj') -c Release -o (Join-Path $root 'dist\relay') --nologo -v q
if ($LASTEXITCODE) { throw 'relay publish failed' }

# Android relay app (needs scripts\setup-android.ps1 and the .NET android workload)
$androidRoot = if ($env:BMW_ANDROID_ROOT) { $env:BMW_ANDROID_ROOT } else { 'C:\Claude\tools\android' }
if (Test-Path (Join-Path $androidRoot 'sdk\platforms\android-36')) {
    & $dn build (Join-Path $root 'src\BmwMcp.RelayApp\BmwMcp.RelayApp.csproj') -c Release --nologo -v q
    if ($LASTEXITCODE) { throw 'relay app build failed' }
    New-Item -ItemType Directory -Force (Join-Path $root 'dist\relay-app') | Out-Null
    Copy-Item (Join-Path $root 'src\BmwMcp.RelayApp\bin\Release\net10.0-android\com.bmwmcp.relay-Signed.apk') (Join-Path $root 'dist\relay-app\bmw-relay.apk') -Force
} else { Write-Host 'Android SDK not installed: skipping the relay app.' -ForegroundColor Yellow }

foreach ($t in 'BmwMcp.SelfTest', 'BmwMcp.RelayTest') {
    & $dn build (Join-Path $root "tests\$t\$t.csproj") -c Release --nologo -v q
    if ($LASTEXITCODE) { throw "$t build failed" }
}
$self = Get-ChildItem (Join-Path $root 'tests\BmwMcp.SelfTest\bin\Release') -Recurse -Filter BmwMcp.SelfTest.exe | Select-Object -First 1
& $self.FullName $serverExe
if ($LASTEXITCODE) { throw 'self-test failed' }
$relay = Get-ChildItem (Join-Path $root 'tests\BmwMcp.RelayTest\bin\Release') -Recurse -Filter BmwMcp.RelayTest.exe | Select-Object -First 1
& $relay.FullName
if ($LASTEXITCODE) { throw 'relay test failed' }
if ($running) { Write-Host 'Tests passed. dist\relay and dist\relay-app are updated; dist\server is NOT (in use).' -ForegroundColor Yellow }
else { Write-Host 'Tests passed. dist\server\bmw-mcp.exe, dist\relay\bmw-relay.exe and dist\relay-app\bmw-relay.apk are ready.' -ForegroundColor Green }
