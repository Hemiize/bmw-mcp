# Runs the per-user .NET 10 SDK in %LOCALAPPDATA%\Microsoft\dotnet if there is one, else dotnet from PATH.
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$userRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
if (Test-Path (Join-Path $userRoot 'dotnet.exe')) {
    $env:DOTNET_ROOT = $userRoot
    & (Join-Path $userRoot 'dotnet.exe') @args
} else {
    & dotnet @args
}
exit $LASTEXITCODE
