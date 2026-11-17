# Fetches only the parts of EdiabasLib this project needs (shallow, sparse clone).
# Source: https://github.com/uholeschak/ediabaslib (GPL-3.0)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dest = Join-Path $root 'vendor\ediabaslib'

if (Test-Path (Join-Path $dest '.git')) {
    Write-Host "EdiabasLib already present in $dest - pulling latest" -ForegroundColor Cyan
    git -C $dest pull --depth 1 --progress
} else {
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Write-Host "Cloning EdiabasLib (shallow, sparse) into $dest" -ForegroundColor Cyan
    git clone --depth 1 --filter=blob:none --sparse --progress https://github.com/uholeschak/ediabaslib.git $dest
    git -C $dest sparse-checkout set --no-cone `
        '/EdiabasLib/EdiabasLib/' `
        '/EdiabasLib/CanAdapterElm/CanAdapterElm.X/main.c' `
        '/EdiabasLib/Directory.Build.props' `
        '/docs/' `
        '/license.md' `
        '/README.md' `
        '/Directory.Build.props'
}

$files = Get-ChildItem $dest -Recurse -File | Where-Object { $_.FullName -notmatch '\\\.git\\' }
$mb = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)
$commit = git -C $dest rev-parse --short HEAD
Write-Host ("Done: {0} files, {1} MB, commit {2}" -f $files.Count, $mb, $commit) -ForegroundColor Green
if (-not (Test-Path (Join-Path $dest 'EdiabasLib\EdiabasLib\EdiabasNet.cs'))) { throw 'Verification failed: EdiabasNet.cs missing' }
Write-Host 'Verified: EdiabasNet.cs present' -ForegroundColor Green
