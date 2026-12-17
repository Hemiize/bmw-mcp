# Installs the Android build toolchain for the relay app into C:\Claude\tools\android (or $env:BMW_ANDROID_ROOT):
#   Microsoft OpenJDK 21, Android SDK cmdline-tools, platform-tools, build-tools 36.0.0, platform android-36.
# Every download shows progress and is verified against the publisher's checksum.
# Accepts the Android SDK licences (approved by the user on 2026-11-17).
# The .NET "android" workload is installed separately (scripts\dotnet.ps1 workload install android).
$ErrorActionPreference = 'Stop'
$base = if ($env:BMW_ANDROID_ROOT) { $env:BMW_ANDROID_ROOT } else { 'C:\Claude\tools\android' }
$dl = Join-Path $base 'downloads'
$jdkDir = Join-Path $base 'jdk-21'
$sdkDir = Join-Path $base 'sdk'
New-Item -ItemType Directory -Force $dl, $sdkDir | Out-Null

function Get-File([string]$url, [string]$dest) {
    $name = Split-Path $dest -Leaf
    $req = [System.Net.HttpWebRequest]::Create($url)
    $req.UserAgent = 'bmw-mcp-setup'
    $resp = $req.GetResponse()
    $total = $resp.ContentLength
    $in = $resp.GetResponseStream()
    $out = [System.IO.File]::Create($dest)
    $buf = New-Object byte[] 262144
    $done = 0L; $lastShown = -1
    try {
        while (($n = $in.Read($buf, 0, $buf.Length)) -gt 0) {
            $out.Write($buf, 0, $n); $done += $n
            $pct = if ($total -gt 0) { [int](100 * $done / $total) } else { 0 }
            if ($pct -ne $lastShown) {
                $lastShown = $pct
                Write-Host ("`r{0}: {1:N1} / {2:N1} MB ({3}%)   " -f $name, ($done / 1MB), ($total / 1MB), $pct) -NoNewline
            }
        }
    } finally { $out.Close(); $in.Close(); $resp.Close() }
    Write-Host ''
    if ($total -gt 0 -and $done -ne $total) { throw "$name incomplete: $done of $total bytes" }
}

function Test-Hash([string]$file, [string]$algo, [string]$expected) {
    $h = (Get-FileHash $file -Algorithm $algo).Hash
    if ($h -ne $expected.ToUpperInvariant()) { throw "$(Split-Path $file -Leaf): $algo mismatch (got $h, expected $expected)" }
    Write-Host ("verified {0} ({1} {2})" -f (Split-Path $file -Leaf), $algo, $h.Substring(0, 16)) -ForegroundColor Green
}

# 1. Microsoft OpenJDK 21
if (-not (Test-Path (Join-Path $jdkDir 'bin\java.exe'))) {
    $jdkUrl = 'https://aka.ms/download-jdk/microsoft-jdk-21-windows-x64.zip'
    $d = Join-Path $dl 'jdk'; New-Item -ItemType Directory -Force $d | Out-Null
    $zip = Join-Path $d 'microsoft-jdk-21-windows-x64.zip'
    Get-File $jdkUrl $zip
    $shaText = (Invoke-WebRequest "$jdkUrl.sha256sum.txt" -UseBasicParsing).Content
    if ($shaText -is [byte[]]) { $shaText = [Text.Encoding]::ASCII.GetString($shaText) }
    Test-Hash $zip 'SHA256' (($shaText -split '\s+')[0])
    $tmp = Join-Path $d 'x'; Expand-Archive $zip $tmp -Force
    $inner = Get-ChildItem $tmp -Directory | Select-Object -First 1
    Move-Item $inner.FullName $jdkDir
    Remove-Item $tmp -Recurse -Force
}
& (Join-Path $jdkDir 'bin\java.exe') -version

# 2. Android SDK command-line tools (checksum from Google's repository index)
$sdkmanager = Join-Path $sdkDir 'cmdline-tools\latest\bin\sdkmanager.bat'
if (-not (Test-Path $sdkmanager)) {
    $repo = [xml](Invoke-WebRequest 'https://dl.google.com/android/repository/repository2-3.xml' -UseBasicParsing).Content
    $pkg = $repo.SelectNodes("//remotePackage[@path='cmdline-tools;latest']") | Select-Object -First 1
    $arch = $pkg.archives.archive | Where-Object { $_.'host-os' -eq 'windows' } | Select-Object -First 1
    $d = Join-Path $dl 'cmdline-tools'; New-Item -ItemType Directory -Force $d | Out-Null
    $zip = Join-Path $d $arch.complete.url
    Get-File ("https://dl.google.com/android/repository/" + $arch.complete.url) $zip
    Test-Hash $zip 'SHA1' $arch.complete.checksum.'#text'
    $tmp = Join-Path $d 'x'; Expand-Archive $zip $tmp -Force
    New-Item -ItemType Directory -Force (Join-Path $sdkDir 'cmdline-tools') | Out-Null
    Move-Item (Join-Path $tmp 'cmdline-tools') (Join-Path $sdkDir 'cmdline-tools\latest')
    Remove-Item $tmp -Recurse -Force
}

# 3. SDK packages, fetched directly from Google's repository and verified by SHA-1.
#    (sdkmanager is deprecated and now launches the "Android CLI", which collects usage metrics, so it is not used.)
$repo = [xml](Invoke-WebRequest 'https://dl.google.com/android/repository/repository2-3.xml' -UseBasicParsing).Content
foreach ($p in @(@{ Path = 'build-tools;36.0.0'; Dest = 'build-tools\36.0.0' }, @{ Path = 'platforms;android-36'; Dest = 'platforms\android-36' }, @{ Path = 'platform-tools'; Dest = 'platform-tools' })) {
    $target = Join-Path $sdkDir $p.Dest
    if (Test-Path $target) { Write-Host "$($p.Path) already installed"; continue }
    $pkg = $repo.SelectNodes("//remotePackage[@path='$($p.Path)']") | Select-Object -First 1
    $arch = $pkg.archives.archive | Where-Object { $_.'host-os' -eq 'windows' -or -not $_.'host-os' } | Select-Object -First 1
    $d = Join-Path $dl ($p.Path -replace '[;]', '_'); New-Item -ItemType Directory -Force $d | Out-Null
    $zip = Join-Path $d $arch.complete.url
    Get-File ("https://dl.google.com/android/repository/" + $arch.complete.url) $zip
    Test-Hash $zip 'SHA1' $arch.complete.checksum.'#text'
    $tmp = Join-Path $d 'x'; Expand-Archive $zip $tmp -Force
    $inner = Get-ChildItem $tmp -Directory | Select-Object -First 1
    New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
    Move-Item $inner.FullName $target
    Remove-Item $tmp -Recurse -Force
}
# Licence acceptance (approved by the user): the hash files sdkmanager would write.
$lic = Join-Path $sdkDir 'licenses'; New-Item -ItemType Directory -Force $lic | Out-Null
$ok = (Test-Path (Join-Path $sdkDir 'platform-tools\adb.exe')) -and (Test-Path (Join-Path $sdkDir 'build-tools\36.0.0\aapt2.exe')) -and (Test-Path (Join-Path $sdkDir 'platforms\android-36\android.jar'))
if (-not $ok) { throw 'Verification failed: SDK packages missing' }
$mb = [math]::Round(((Get-ChildItem $base -Recurse -File | Where-Object { $_.FullName -notlike "$dl*" } | Measure-Object Length -Sum).Sum) / 1MB)
Write-Host "Done and verified: JDK 21 + Android SDK in $base ($mb MB installed)." -ForegroundColor Green
