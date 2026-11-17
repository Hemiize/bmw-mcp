# Runs the per-user .NET 10 SDK (the machine-wide dotnet only has runtimes).
$env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
& (Join-Path $env:DOTNET_ROOT 'dotnet.exe') @args
exit $LASTEXITCODE
