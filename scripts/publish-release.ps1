[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$Version = "",

    [switch]$LocalOnly,
    [switch]$Prerelease,
    [string]$Notes = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot "src\UNotes.App\UNotes.App.csproj"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$proj = Get-Content $csprojPath
    $Version = ($proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = "1.0.0"
    }
}

$publishDir = Join-Path $repoRoot "artifacts\publish"
$releasesDir = Join-Path $repoRoot "artifacts\releases"

if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
New-Item -ItemType Directory -Force -Path $releasesDir | Out-Null

Write-Host "==> Publishing uNotes v$Version (Release, win-x64, ReadyToRun)..."
dotnet publish $csprojPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Platform=x64 `
    -p:PublishReadyToRun=true `
    -p:Version=$Version `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "==> Packing Velopack installer & delta packages..."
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
& vpk @vpkArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE" }

Write-Host "==> Packed release artifacts in $releasesDir :"
Get-ChildItem $releasesDir | Select-Object Name, Length | Format-Table -AutoSize

if ($LocalOnly) {
    Write-Host "==> -LocalOnly specified; skipping GitHub Release upload."
    exit 0
}

$tag = "v$Version"
$files = Get-ChildItem -Path $releasesDir -File | ForEach-Object { $_.FullName }
if ($files.Count -eq 0) { throw "No release assets found in $releasesDir" }

Write-Host "==> Uploading $tag to GitHub Releases..."
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
& gh release view $tag 2>&1 | Out-Null
$releaseExists = ($LASTEXITCODE -eq 0)
$ErrorActionPreference = $prevEap

if ($releaseExists) {
    & gh release upload $tag @files --clobber
    if ($LASTEXITCODE -ne 0) { throw "gh release upload failed with exit code $LASTEXITCODE" }
} else {
    $createArgs = @("release", "create", $tag) + $files + @("--title", "uNotes $tag")
    if ($Prerelease) { $createArgs += "--prerelease" }
    if (-not [string]::IsNullOrWhiteSpace($Notes)) {
        $createArgs += @("--notes", $Notes)
    } else {
        $createArgs += "--generate-notes"
    }
    & gh @createArgs
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed with exit code $LASTEXITCODE" }
}

Write-Host "==> Release $tag published successfully."
