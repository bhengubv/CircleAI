# Publish CircleAI 3.9.4 — ONE package, both feeds. publish-3.9.3.ps1 with the version
# moved, and two changes the 3.9.3 run taught:
#
#   - NUGET.ORG IS NOT PUSHED FROM HERE. Since 2026-11-28 it takes the package from the
#     PUBLISHED GitHub release page through Trusted Publishing - the workflow nuget.yml in
#     bhengubv/thegeeknetwork, with no key at all. The stored keys get a 403; 3.9.3's run
#     tried one and its nuget.org half failed. This script prints the command instead.
#   - -NoPack PUSHES THE PACKAGE ALREADY HERE, so GitHub Packages gets the same bytes the
#     release page and nuget.org have. A pack is not byte for byte the same twice, and the
#     3.9.3 script deleted nupkgs\ and packed again on every run.
#
# -DryRun: check the version and pack, push nothing, so the package can be read before it
# is on a feed - a published version cannot be taken back.
#
# Carried forward, because each was a real defect:
#   - NO cleartext token: gh auth token, held for one invocation, never persisted, never echoed.
#   - ASK THE FEED AFTERWARDS. --skip-duplicate makes a push that changed nothing exit 0, so
#     a half-published release looks identical to a finished one.
#   - Narration uses Write-Host, not Write-Output: everything a PowerShell function writes to
#     the output stream becomes its return value.

param([switch] $DryRun, [switch] $NoPack)

$ErrorActionPreference = 'Stop'

$version = '3.9.4'
$repo    = Split-Path $PSScriptRoot -Parent
$proj    = Join-Path $repo 'src\CircleAI\CircleAI.csproj'
$outDir  = Join-Path $repo 'nupkgs'

$GITHUB = 'https://nuget.pkg.github.com/bhengubv/index.json'

# Visual Studio's MSBuild, found the way Visual Studio says to find it, for everything
# that evaluates or builds. Only the push below uses the dotnet CLI: MSBuild has no push.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild `
               -find 'MSBuild\**\Bin\amd64\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw "Visual Studio's MSBuild was not found (vswhere)" }

# ── Version, by evaluation rather than by reading ───────────────────────────────
# The 3.7.0 cut moved <Version> and left <AssemblyVersion> and <FileVersion> on
# 3.6.0.0, so packages went out at the new number carrying assemblies stamped the
# old one. All three are checked.
foreach ($pair in @(@{ P = 'Version';         W = $version },
                    @{ P = 'AssemblyVersion'; W = "$version.0" },
                    @{ P = 'FileVersion';     W = "$version.0" },
                    @{ P = 'PackageVersion';  W = $version })) {
    $got = (& $msbuild $proj "-getProperty:$($pair.P)" -nologo 2>&1 | Out-String).Trim()
    if ($got -ne $pair.W) { throw "$($pair.P) is '$got', expected '$($pair.W)'" }
}
Write-Host "VERSION OK: Version/PackageVersion $version, Assembly/File $version.0"

# ── Pack ────────────────────────────────────────────────────────────────────────
if (-not $NoPack) {
    if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
    New-Item -ItemType Directory -Path $outDir | Out-Null

    # Restore, then pack, which builds every platform - on the workstation, so one node, no
    # node reuse, no compiler server, low priority. NOT quiet: that hid the NU5xxx warnings.
    & $msbuild $proj -restore -t:Pack -p:Configuration=Release "-p:PackageOutputPath=$outDir\" `
        -m:1 -nodeReuse:false -lowPriority -p:UseSharedCompilation=false -v:m -nologo
    if ($LASTEXITCODE -ne 0) { throw "pack failed with exit $LASTEXITCODE" }
}

$pkgs = @(Get-ChildItem $outDir -Filter '*.nupkg' -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*.symbols.*' })
if ($pkgs.Count -ne 1) {
    throw "expected exactly one package in $outDir, got $($pkgs.Count): $($pkgs.Name -join ', ')"
}
$pkg = $pkgs[0]
if ($pkg.Name -ne "CircleAI.$version.nupkg") {
    throw "packed $($pkg.Name), expected CircleAI.$version.nupkg"
}
Write-Host ("PACKAGE: {0}  {1:N1} MB" -f $pkg.Name, ($pkg.Length / 1MB))

# ── What is inside, before anything is pushed ───────────────────────────────────
# Every check above passes for a package that is wrong inside, because none of them
# opens it. A pack that lost a platform, or one that hands ASP.NET Core to iOS - which
# fails every iPhone app that references it, as 3.8.0 did to every android app - would
# publish green. One package means this is the only place a platform can go missing.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($pkg.FullName)
try {
    $entries = @($zip.Entries | ForEach-Object FullName)
    $reader  = New-Object IO.StreamReader(($zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1).Open())
    [xml] $nuspec = $reader.ReadToEnd()
    $reader.Dispose()
} finally { $zip.Dispose() }
$libs = @($entries | Where-Object { $_ -like 'lib/*/CircleAI.dll' } | ForEach-Object { ($_ -split '/')[1] })
$want = @('net9.0', 'net10.0', 'net10.0-android', 'net10.0-ios', 'net10.0-maccatalyst', 'net10.0-windows')
$missing = @($want | Where-Object { $w = $_; -not ($libs | Where-Object { $_ -eq $w -or $_ -like "$w[0-9]*" }) })
$meta = $nuspec.package.metadata
$asp = @(@($meta.frameworkReferences.group) | Where-Object { $_ -and (@($_.frameworkReference | ForEach-Object name) -contains 'Microsoft.AspNetCore.App') } | ForEach-Object targetFramework)
$aspOnDevices = @($asp | Where-Object { $_ -match 'android|ios|maccatalyst' })
$noEssentials = @(@($meta.dependencies.group) | Where-Object { $_ -and $_.targetFramework -match 'android|ios|maccatalyst' -and -not (@($_.dependency | ForEach-Object id) -contains 'Microsoft.Maui.Essentials') } | ForEach-Object targetFramework)
$wrong = @()
# What package consumers get beyond lib/: Whisper's natives through the buildTransitive
# targets, and the fence that keeps iPhone-device natives out of simulator and Mac builds.
foreach ($must in @('buildTransitive/CircleAI.targets', 'runtimes/iossimulator-arm64/native/_._', 'runtimes/maccatalyst-arm64/native/_._')) {
    if ($entries -notcontains $must) { $wrong += "no $must" }
}
if ($missing)      { $wrong += "no lib/ for $($missing -join ', ')" }
if ($aspOnDevices) { $wrong += "ASP.NET Core framework reference on $($aspOnDevices -join ', ')" }
if ($noEssentials) { $wrong += "no Microsoft.Maui.Essentials dependency on $($noEssentials -join ', ')" }
if ($wrong) { throw "the package is wrong inside: $($wrong -join '; ')" }
Write-Host "CONTENTS OK: lib/ $($libs -join ', '); ASP.NET Core only on $($asp -join ', ')"

if ($DryRun) { Write-Host "DRY RUN: nothing pushed. The package is in $outDir."; return }

# ── GitHub Packages (the mirror) ────────────────────────────────────────────────
$ghKey = (& gh auth token 2>&1 | Out-String).Trim()
if (-not $ghKey) { throw 'gh auth token returned nothing - needs write:packages' }

Write-Host ""
Write-Host "=== GitHub Packages ==="
# --timeout: dotnet nuget push gives up after 300 s. On 2026-12-23 the 110.6 MB package took longer than
# that on this line and was cancelled twice ("The operation was canceled.").
$log = & dotnet nuget push $pkg.FullName --source $GITHUB --api-key $ghKey --skip-duplicate --timeout 1800 2>&1
$joined = $log | Out-String
$failed = 0
if ($LASTEXITCODE -ne 0) {
    # Never print the whole log: a key can surface in a diagnostic line.
    $line = ($log | Select-String 'error|Forbidden|Unauthorized|Conflict' | Select-Object -First 1)
    $msg  = if ($line) { "$line".Trim() } else { "exit $LASTEXITCODE" }
    Write-Host ("  FAILED: " + ($msg -replace [regex]::Escape($ghKey), '<redacted>'))
    $failed = 1
}
elseif ($joined -match 'already exists|skipping') { Write-Host '  SKIPPED (already at this version)' }
else                                               { Write-Host '  PUSHED' }

# ── nuget.org (the primary): the workflow, from the published release page ──────
Write-Host ""
Write-Host "=== nuget.org ==="
Write-Host "  Not pushed from here. Once the v$version release page is PUBLISHED with the .nupkg, the .snupkg"
Write-Host "  and SHA256SUMS on it, run nuget.yml with the SHA-256 of that SHA256SUMS:"
Write-Host "    gh workflow run nuget.yml -R bhengubv/thegeeknetwork -f repository=bhengubv/CircleAI -f tag=v$version -f sums=<sha256>"

# ── Ask the feeds ───────────────────────────────────────────────────────────────
Write-Host ""
Write-Host '=== verification: what the feeds serve ==='

$onNuget = $false
try {
    $r = Invoke-RestMethod -Uri 'https://api.nuget.org/v3-flatcontainer/circleai/index.json' -TimeoutSec 30
    $onNuget = $r.versions -contains $version
} catch { }
Write-Host ("  nuget.org       CircleAI {0}: {1}" -f $version, $onNuget)
if (-not $onNuget) { Write-Host '    (expected until the workflow has run; nuget.org then lags by minutes - re-check rather than re-push)' }

$onGitHub = $false
try {
    $v = Invoke-RestMethod -Uri 'https://api.github.com/users/bhengubv/packages/nuget/CircleAI/versions?per_page=100' `
         -Headers @{ Authorization = "Bearer $ghKey"; Accept = 'application/vnd.github+json' } -TimeoutSec 30
    $onGitHub = @($v.name) -contains $version
} catch { }
Write-Host ("  GitHub Packages CircleAI {0}: {1}" -f $version, $onGitHub)

if ($failed -gt 0) { throw "GitHub Packages failed" }
Write-Host ""
Write-Host "DONE. CircleAI $version on GitHub Packages; nuget.org through the workflow."
