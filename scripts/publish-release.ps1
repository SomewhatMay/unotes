#Requires -Version 7
<#
.SYNOPSIS
  Builds and packs one uNotes release, then publishes it online.

  Releases are normally published by the Release workflow. Use -LocalOnly to test packaging here.
#>
[CmdletBinding()]
param(
    [ValidateSet("stable", "beta", "nightly")]
    [string]$Channel = "stable",

    # Defaults to the channel's next version (see resolve-version.ps1).
    [string]$Version = "",

    [switch]$LocalOnly
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot "src\UNotes.App\UNotes.App.csproj"
$publishDir = Join-Path $repoRoot "artifacts\publish"
$releasesDir = Join-Path $repoRoot "artifacts\releases"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = & (Join-Path $PSScriptRoot "resolve-version.ps1") -Channel $Channel
}

# The app reads its channel from the version label, so a mismatch would strand users on the wrong feed.
$pattern = switch ($Channel) {
    "stable"  { '^\d+\.\d+\.\d+$' }
    "beta"    { '^\d+\.\d+\.\d+-beta\.\d+$' }
    "nightly" { '^\d+\.\d+\.\d+-nightly\.\d+\.\d+$' }
}
if ($Version -notmatch $pattern) { throw "Version '$Version' is not a valid $Channel version." }
$tag = "v$Version"

$allReleases = @()
if (-not $LocalOnly) {
    $releasesJson = & gh release list --limit 100 --json tagName,isPrerelease,isDraft,publishedAt
    if ($LASTEXITCODE -ne 0) { throw "Could not list releases." }
    $allReleases = @($releasesJson | ConvertFrom-Json)
    if ($allReleases.tagName -contains $tag) { throw "$tag is already published. Released versions are never replaced." }
}

# Start clean so packages from an earlier version are never uploaded with this one.
foreach ($dir in @($publishDir, $releasesDir)) {
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

Write-Host "==> Publishing uNotes $tag ($Channel, win-x64, ReadyToRun)..."
dotnet publish $csprojPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Platform=x64 `
    -p:PublishReadyToRun=true `
    -p:Version=$Version `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "==> Packing installer..."
$vpkArgs = @(
    "pack",
    "--packId", "uNotes",
    "--packTitle", "uNotes",
    "--packAuthors", "SomewhatMay",
    "--packVersion", $Version,
    "--runtime", "win-x64",
    "--packDir", $publishDir,
    "--mainExe", "UNotes.App.exe",
    "--icon", (Join-Path $repoRoot "src\UNotes.App\Assets\unotes.ico"),
    "--outputDir", $releasesDir
)
# Stable keeps the packager's default "win" feed, which every existing install reads.
if ($Channel -ne "stable") { $vpkArgs += @("--channel", $Channel) }
& vpk @vpkArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE" }

Get-ChildItem $releasesDir | Select-Object Name, Length | Format-Table -AutoSize

if ($LocalOnly) {
    Write-Host "==> -LocalOnly: not uploaded. Files are in $releasesDir"
    exit 0
}

$files = @(Get-ChildItem -Path $releasesDir -File | ForEach-Object { $_.FullName })
$commit = & git -C $repoRoot rev-parse HEAD
$createArgs = @("release", "create", $tag) + $files + @("--target", $commit, "--title", "uNotes $tag", "--generate-notes")

$latestStable = ($allReleases | Where-Object { -not $_.isPrerelease -and -not $_.isDraft } | Sort-Object publishedAt -Descending | Select-Object -First 1).tagName
if ($latestStable) { $createArgs += @("--notes-start-tag", $latestStable) }

if ($Channel -eq "stable") {
    $createArgs += "--latest"
} else {
    $createArgs += @("--prerelease", "--latest=false", "--notes", "**$Channel build.** May be unstable. For everyday use, install the [latest stable release](https://github.com/SomewhatMay/unotes/releases/latest).")
}
Write-Host "==> Uploading $tag to the releases page..."
& gh @createArgs
if ($LASTEXITCODE -ne 0) { throw "gh release create failed with exit code $LASTEXITCODE" }

# uNotes only reads the 10 newest releases when it checks for updates. Old pre-releases must
# go, or they would push the stable release out of that window and stable users would stop updating.
$keep = @{ nightly = 2; beta = 4 }
$releasesAfterCreate = @($allReleases) + @([pscustomobject]@{
    tagName      = $tag
    isPrerelease = ($Channel -ne "stable")
    isDraft      = $false
    publishedAt  = (Get-Date).ToUniversalTime().ToString("o")
})
foreach ($label in $keep.Keys) {
    $stale = @($releasesAfterCreate |
        Where-Object { $_.isPrerelease -and $_.tagName -like "*-$label.*" } |
        Sort-Object publishedAt -Descending |
        Select-Object -Skip $keep[$label] |
        Select-Object -ExpandProperty tagName)
    foreach ($old in $stale) {
        if (-not $old) { continue }
        Write-Host "==> Removing superseded $old"
        # Beta tags stay, because the next beta number is counted from them.
        $deleteArgs = @("release", "delete", $old, "--yes")
        if ($label -eq "nightly") { $deleteArgs += "--cleanup-tag" }
        & gh @deleteArgs
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove $old" }
    }
}

Write-Host "==> $tag published."
