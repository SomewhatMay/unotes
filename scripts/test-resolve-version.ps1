# Checks resolve-version.ps1 against fixed tag lists. Needs no network.
$ErrorActionPreference = "Stop"
$resolve = Join-Path $PSScriptRoot "resolve-version.ps1"
$failed = 0

function Assert-Version([string]$Expected, [string]$Channel, [string[]]$Tags, [string]$Project = "1.0.2") {
    $actual = & $resolve -Channel $Channel -Tags $Tags -ProjectVersion $Project -Date "20261228" -Build 7
    if ($actual -ceq $Expected) { Write-Host "ok    $Channel -> $actual" }
    else { Write-Host "FAIL  $Channel expected $Expected, got $actual"; $script:failed++ }
}

$shipped = @("v1.0.0", "v1.0.1", "v1.0.2")
Assert-Version "1.0.0" stable @() "1.0.0"
Assert-Version "1.0.3" stable $shipped
Assert-Version "1.0.11" stable @("v1.0.9", "v1.0.10")
Assert-Version "1.0.3-beta.1" beta $shipped
Assert-Version "1.0.3-beta.11" beta ($shipped + "v1.0.3-beta.2" + "v1.0.3-beta.10")
Assert-Version "1.0.3" stable ($shipped + "v1.0.3-beta.2")
Assert-Version "1.0.4-beta.1" beta ($shipped + "v1.0.3-beta.2" + "v1.0.3")
Assert-Version "1.1.0-beta.1" beta $shipped "1.1.0"
Assert-Version "1.1.0-nightly.20261228.7" nightly ($shipped + "v1.1.0-beta.1")
Assert-Version "1.0.3-nightly.20261228.7" nightly ($shipped + "v1.0.3-nightly.20261227.6")

if ($failed) { throw "$failed version check(s) failed." }
