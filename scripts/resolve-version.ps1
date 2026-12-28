<#
.SYNOPSIS
  Works out the next version for a release channel from the tags that already exist.

  stable   1.0.3                      next patch, or <Version> in UNotes.App.csproj when that is higher
  beta     1.0.3-beta.1               counts up until that version ships as stable
  nightly  1.0.3-nightly.20261228.42  date plus CI run number
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet("stable", "beta", "nightly")]
    [string]$Channel,

    [int]$Build = 0,
    [string]$Date = (Get-Date).ToUniversalTime().ToString("yyyyMMdd"),

    # Default to the repo; passed explicitly by the script's tests.
    [AllowEmptyCollection()][string[]]$Tags,
    [string]$ProjectVersion
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not $PSBoundParameters.ContainsKey("Tags")) {
    $Tags = @(& git -C $repoRoot ls-remote --tags --refs origin | ForEach-Object { ($_ -split "refs/tags/")[1] })
    if ($LASTEXITCODE -ne 0) { throw "Could not list tags from origin." }
}
if (-not $ProjectVersion) {
    [xml]$project = Get-Content (Join-Path $repoRoot "src\UNotes.App\UNotes.App.csproj")
    $ProjectVersion = $project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}

$cores = @([version]$ProjectVersion)
foreach ($tag in $Tags) {
    if ($tag -match '^v(\d+)\.(\d+)\.(\d+)$') {
        $cores += [version]"$($Matches[1]).$($Matches[2]).$([int]$Matches[3] + 1)"
    } elseif ($tag -match '^v(\d+\.\d+\.\d+)-beta\.\d+$') {
        $cores += [version]$Matches[1]
    }
}
$core = ($cores | Sort-Object -Descending | Select-Object -First 1).ToString(3)

switch ($Channel) {
    "stable"  { $core }
    "nightly" { "$core-nightly.$Date.$Build" }
    "beta" {
        $last = 0
        foreach ($tag in $Tags) {
            if ($tag -match "^v$([regex]::Escape($core))-beta\.(\d+)$") { $last = [math]::Max($last, [int]$Matches[1]) }
        }
        "$core-beta.$($last + 1)"
    }
}
