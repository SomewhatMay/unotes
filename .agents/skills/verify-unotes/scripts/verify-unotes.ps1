[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Command = "--help",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [ValidateRange(1, 50)]
    [int]$Runs = 5,

    [switch]$DryRun,
    [switch]$KeepArtifacts,
    [switch]$Serial,
    [switch]$NoBuild,
    [switch]$CoreOnly,
    [switch]$Help
)

$ErrorActionPreference = "Stop"

function Show-Help {
    @"
verify-unotes.ps1 - Verification helper for uNotes

USAGE:
  verify-unotes.ps1 <command> [-Configuration Release|Debug] [-Runs 5] [-DryRun] [-KeepArtifacts] [-Serial] [-NoBuild] [-CoreOnly]

COMMANDS:
  doctor      Read-only environment, solution, binary, and PDF engine health check.
  build       Build uNotes.sln (or only UNotes.Core.Tests with -CoreOnly) for the specified configuration (default: Release).
              Uses parallel MSBuild by default; pass -Serial (-m:1) only in restricted sandboxes.
  test-core   Run unit test suite in tests/UNotes.Core.Tests (pass -NoBuild to skip MSBuild when already built).
  smoke       Launch UNotes.App.exe with --stress-10k --benchmark --simulate-device-lost
              --diagnostics-out <file> --exit-after-diagnostics and validate all Go/No-Go gates.
  swiftness   Run UNotes.App.exe --swiftness-bench N times (default 5) and report medians + min-max spreads.
  ink-perf    Run UNotes.App.exe --ink-perf-bench N times (default 5) and report medians + min-max spreads.
  cleanup     Stop tracked UNotes.App PIDs and remove temporary .verify-unotes artifacts.
              Supports -DryRun.
  --help      Show this help message.

OUTPUT:
  All commands emit structured JSON to stdout and exit 0 on success, non-zero on failure.
"@
}

if ($Help -or $Command -in @("--help", "-h", "help", "/?")) {
    Show-Help
    exit 0
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
$SlnPath = Join-Path $RepoRoot "uNotes.sln"
$StateDir = Join-Path $RepoRoot ".verify-unotes"
$PidFile = Join-Path $StateDir "pids.json"

function Get-DotnetPath {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $fallback = "C:\Program Files\dotnet\dotnet.exe"
    if (Test-Path $fallback) { return $fallback }
    return $null
}

function Get-AppExePath([string]$Config) {
    $candidates = @(
        (Join-Path $RepoRoot "src\UNotes.App\bin\x64\$Config\net9.0-windows10.0.19041.0\win-x64\UNotes.App.exe"),
        (Join-Path $RepoRoot "src\UNotes.App\bin\$Config\net9.0-windows10.0.19041.0\win-x64\UNotes.App.exe")
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    return $candidates[0]
}

function Find-PdfiumDll([string]$AppDir) {
    if (-not (Test-Path $AppDir)) { return $null }
    $found = Get-ChildItem -Path $AppDir -Filter "pdfium.dll" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { return $found.FullName }
    return $null
}

function Write-JsonResult([hashtable]$Obj, [int]$ExitCode = 0) {
    $Obj | ConvertTo-Json -Depth 8
    exit $ExitCode
}

function Read-TrackedPids {
    $result = New-Object System.Collections.Generic.List[int]
    if (-not (Test-Path $PidFile)) { return @() }
    try {
        $parsed = Get-Content $PidFile -Raw | ConvertFrom-Json
        $items = if ($null -ne $parsed -and $parsed.PSObject.Properties["pids"]) { $parsed.pids } else { $parsed }
        foreach ($item in @($items)) {
            $n = 0
            if ($null -ne $item -and [int]::TryParse("$item", [ref]$n) -and -not $result.Contains($n)) {
                $result.Add($n)
            }
        }
    } catch {}
    return $result.ToArray()
}

function Save-TrackedPid([int]$ProcessId) {
    if (-not (Test-Path $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }
    $pids = New-Object System.Collections.Generic.List[int]
    foreach ($existing in (Read-TrackedPids)) { $pids.Add($existing) }
    if (-not $pids.Contains($ProcessId)) { $pids.Add($ProcessId) }
    [ordered]@{ pids = $pids.ToArray() } | ConvertTo-Json -Depth 4 | Set-Content -Path $PidFile -Encoding UTF8
}

$Dotnet = Get-DotnetPath

switch ($Command) {
    "doctor" {
        $appExe = Get-AppExePath $Configuration
        $appDir = Split-Path $appExe -Parent
        $pdfium = Find-PdfiumDll $appDir
        $sdkVersion = $null
        if ($Dotnet) {
            try { $sdkVersion = (& $Dotnet --version 2>$null).Trim() } catch {}
        }

        $checks = [ordered]@{
            dotnetFound   = [bool]$Dotnet
            dotnetPath    = $Dotnet
            dotnetVersion = $sdkVersion
            solutionExists = (Test-Path $SlnPath)
            appExePath    = $appExe
            appExeExists  = (Test-Path $appExe)
            pdfiumDll     = $pdfium
            pdfiumExists  = [bool]$pdfium
            skillFilesOk  = (Test-Path (Join-Path $RepoRoot ".agents\skills\verify-unotes\SKILL.md")) -and
                            (Test-Path (Join-Path $RepoRoot ".claude\skills\verify-unotes\SKILL.md"))
        }

        $ok = $checks.dotnetFound -and $checks.solutionExists -and $checks.skillFilesOk
        $hint = if (-not $checks.dotnetFound) {
            "Install .NET 9 SDK."
        } elseif (-not $checks.solutionExists) {
            "uNotes.sln not found at $SlnPath."
        } elseif (-not $checks.appExeExists) {
            "App not built yet for $Configuration. Run: verify-unotes.ps1 build -Configuration $Configuration"
        } else {
            "Ready."
        }

        Write-JsonResult ([ordered]@{
            command       = "doctor"
            configuration = $Configuration
            ok            = $ok
            built         = ($checks.appExeExists -and $checks.pdfiumExists)
            checks        = $checks
            nextStep      = $hint
        }) $(if ($ok) { 0 } else { 1 })
    }

    "build" {
        if (-not $Dotnet) {
            Write-JsonResult ([ordered]@{ command = "build"; ok = $false; error = "dotnet SDK not found. Install .NET 9 SDK." }) 1
        }
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $targetPath = if ($CoreOnly) { Join-Path $RepoRoot "tests\UNotes.Core.Tests\UNotes.Core.Tests.csproj" } else { $SlnPath }
        $hasAssets = if ($CoreOnly) {
            (Test-Path (Join-Path $RepoRoot "src\UNotes.Core\obj\project.assets.json")) -and
            (Test-Path (Join-Path $RepoRoot "tests\UNotes.Core.Tests\obj\project.assets.json"))
        } else {
            (Test-Path (Join-Path $RepoRoot "src\UNotes.Core\obj\project.assets.json")) -and
            (Test-Path (Join-Path $RepoRoot "src\UNotes.App\obj\project.assets.json")) -and
            (Test-Path (Join-Path $RepoRoot "tests\UNotes.Core.Tests\obj\project.assets.json"))
        }
        $buildArgs = @("build", $targetPath, "-c", $Configuration, "--nologo")
        if ($Serial) { $buildArgs += "-m:1" } else { $buildArgs += "-m" }
        if ($hasAssets) { $buildArgs += "--no-restore" }
        $output = & $Dotnet @buildArgs 2>&1 | Out-String
        $code = $LASTEXITCODE
        $sw.Stop()

        $appExe = Get-AppExePath $Configuration
        $appDir = Split-Path $appExe -Parent
        $pdfium = Find-PdfiumDll $appDir
        $ok = if ($CoreOnly) { ($code -eq 0) } else { ($code -eq 0) -and (Test-Path $appExe) -and [bool]$pdfium }

        Write-JsonResult ([ordered]@{
            command       = "build"
            configuration = $Configuration
            coreOnly      = [bool]$CoreOnly
            serial        = [bool]$Serial
            ok            = $ok
            exitCode      = $code
            elapsedMs     = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
            appExe        = $appExe
            appExeExists  = (Test-Path $appExe)
            pdfiumDll     = $pdfium
            outputTail    = ($output -split "`r?`n" | Select-Object -Last 20) -join "`n"
        }) $(if ($ok) { 0 } else { 1 })
    }

    "test-core" {
        if (-not $Dotnet) {
            Write-JsonResult ([ordered]@{ command = "test-core"; ok = $false; error = "dotnet SDK not found." }) 1
        }
        $testProj = Join-Path $RepoRoot "tests\UNotes.Core.Tests\UNotes.Core.Tests.csproj"
        if (-not (Test-Path $testProj)) {
            Write-JsonResult ([ordered]@{ command = "test-core"; ok = $false; error = "Test project not found at $testProj." }) 1
        }
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $hasAssets = (Test-Path (Join-Path $RepoRoot "src\UNotes.Core\obj\project.assets.json")) -and
                     (Test-Path (Join-Path $RepoRoot "tests\UNotes.Core.Tests\obj\project.assets.json"))
        $testArgs = @("test", $testProj, "-c", $Configuration, "--nologo", "--verbosity", "normal")
        if ($NoBuild) {
            $testArgs += "--no-build"
        } else {
            if ($Serial) { $testArgs += "-m:1" } else { $testArgs += "-m" }
            if ($hasAssets) { $testArgs += "--no-restore" }
        }
        $output = & $Dotnet @testArgs 2>&1 | Out-String
        $code = $LASTEXITCODE
        $sw.Stop()

        Write-JsonResult ([ordered]@{
            command       = "test-core"
            configuration = $Configuration
            noBuild       = [bool]$NoBuild
            ok            = ($code -eq 0)
            exitCode      = $code
            elapsedMs     = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
            outputTail    = ($output -split "`r?`n" | Select-Object -Last 30) -join "`n"
        }) $(if ($code -eq 0) { 0 } else { 1 })
    }

    "smoke" {
        $appExe = Get-AppExePath $Configuration
        if (-not (Test-Path $appExe)) {
            Write-JsonResult ([ordered]@{
                command = "smoke"
                ok      = $false
                error   = "UNotes.App.exe not found at $appExe. Run: verify-unotes.ps1 build -Configuration $Configuration"
            }) 1
        }

        if (-not (Test-Path $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }
        $diagPath = Join-Path $StateDir "smoke-$Configuration.diag.json"
        if (Test-Path $diagPath) { Remove-Item $diagPath -Force }

        $argsList = @("--stress-10k", "--benchmark", "--simulate-device-lost", "--diagnostics-out", $diagPath, "--exit-after-diagnostics")

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $proc = Start-Process -FilePath $appExe -ArgumentList $argsList -PassThru
        Save-TrackedPid $proc.Id

        $timeoutMs = 60000
        $exited = $proc.WaitForExit($timeoutMs)
        $sw.Stop()

        if (-not $exited) {
            try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {}
            Write-JsonResult ([ordered]@{
                command = "smoke"
                ok      = $false
                error   = "UNotes.App.exe timed out after $timeoutMs ms."
                pid     = $proc.Id
            }) 1
        }

        $diag = $null
        if (Test-Path $diagPath) {
            $diag = Get-Content $diagPath -Raw | ConvertFrom-Json
        }

        $gates = [ordered]@{}
        $ok = ($proc.ExitCode -eq 0) -and ($null -ne $diag)
        if ($diag) {
            $gates.swapChainAttached = [bool]$diag.swapChainAttached
            $gates.independentInputInitialized = [bool]$diag.independentInputInitialized
            $gates.framePrepP95Under16Ms = ([double]$diag.framePrepP95Ms -lt 16.0)
            $gates.strokeEraseP95Under4Ms = ([double]$diag.strokeEraseP95Ms -le 4.0)
            $gates.precisionEraseP95Under4Ms = ([double]$diag.precisionEraseP95Ms -le 4.0)
            $gates.deviceLostRecoveryOk = [bool]$diag.deviceLostRecoverySucceeded -and ([double]$diag.deviceLostRecoveryMs -lt 250.0)
            foreach ($v in $gates.Values) {
                if (-not $v) { $ok = $false }
            }
        }

        if (-not $KeepArtifacts -and (Test-Path $diagPath)) {
            Remove-Item $diagPath -Force -ErrorAction SilentlyContinue
        }

        Write-JsonResult ([ordered]@{
            command       = "smoke"
            configuration = $Configuration
            ok            = $ok
            exitCode      = $proc.ExitCode
            elapsedMs     = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
            gates         = $gates
            diagnostics   = $diag
        }) $(if ($ok) { 0 } else { 1 })
    }

    "swiftness" {
        $appExe = Get-AppExePath $Configuration
        if (-not (Test-Path $appExe)) {
            Write-JsonResult ([ordered]@{
                command = "swiftness"
                ok      = $false
                error   = "UNotes.App.exe not found at $appExe. Run: verify-unotes.ps1 build -Configuration $Configuration"
            }) 1
        }

        if (-not (Test-Path $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }

        function Get-Median([double[]]$Values) {
            if ($null -eq $Values -or $Values.Length -eq 0) { return 0.0 }
            $sorted = $Values | Sort-Object
            $mid = [int][math]::Floor($sorted.Length / 2)
            if ($sorted.Length % 2 -eq 1) {
                return [double]$sorted[$mid]
            }
            return ([double]$sorted[$mid - 1] + [double]$sorted[$mid]) / 2.0
        }

        $metricNames = @(
            "appLaunchToActivatedMs",
            "sqliteOpenExistingDbMs",
            "notebookOpenSmallMs",
            "notebookOpen10kMs",
            "tabSwitchToLibraryMs",
            "tabSwitchToNotebookMs",
            "inactiveTabWakeupsPerSec",
            "steadyWorkingSetMb",
            "peakWorkingSetMb",
            "residentVramMb",
            "framePrepP99Ms"
        )

        $samples = @{}
        foreach ($m in $metricNames) {
            $samples[$m] = New-Object System.Collections.Generic.List[double]
        }

        $totalErrors = 0
        $completedRuns = 0
        $lastWorkDone = $null
        $runDetails = New-Object System.Collections.Generic.List[object]
        $timeoutMs = 60000

        for ($r = 1; $r -le $Runs; $r++) {
            $diagPath = Join-Path $StateDir "swiftness-$Configuration-run$r.diag.json"
            if (Test-Path $diagPath) { Remove-Item $diagPath -Force }

            $argsList = @("--swiftness-bench", "--diagnostics-out", $diagPath)
            $proc = Start-Process -FilePath $appExe -ArgumentList $argsList -PassThru
            Save-TrackedPid $proc.Id

            $exited = $proc.WaitForExit($timeoutMs)
            if (-not $exited) {
                try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {}
                $totalErrors++
                continue
            }

            if ($proc.ExitCode -ne 0 -or -not (Test-Path $diagPath)) {
                $totalErrors++
                if (-not $KeepArtifacts -and (Test-Path $diagPath)) {
                    Remove-Item $diagPath -Force -ErrorAction SilentlyContinue
                }
                continue
            }

            $diag = Get-Content $diagPath -Raw | ConvertFrom-Json
            if (-not $KeepArtifacts) {
                Remove-Item $diagPath -Force -ErrorAction SilentlyContinue
            }

            $runErrors = [int]$diag.errorCount
            $totalErrors += $runErrors
            $completedRuns++
            $lastWorkDone = $diag.workDone

            foreach ($m in $metricNames) {
                $samples[$m].Add([double]$diag.$m)
            }
            $runDetails.Add($diag)
        }

        $medians = [ordered]@{}
        $spreads = [ordered]@{}
        foreach ($m in $metricNames) {
            $vals = $samples[$m].ToArray()
            if ($vals.Length -gt 0) {
                $sorted = $vals | Sort-Object
                $medians[$m] = [math]::Round((Get-Median $vals), 2)
                $spreads[$m] = [ordered]@{
                    min = [math]::Round([double]$sorted[0], 2)
                    max = [math]::Round([double]$sorted[$sorted.Length - 1], 2)
                }
            } else {
                $medians[$m] = 0.0
                $spreads[$m] = [ordered]@{ min = 0.0; max = 0.0 }
            }
        }

        $ok = ($completedRuns -eq $Runs) -and ($totalErrors -eq 0)

        Write-JsonResult ([ordered]@{
            command       = "swiftness"
            configuration = $Configuration
            ok            = $ok
            runs          = $completedRuns
            requestedRuns = $Runs
            errorCount    = $totalErrors
            medians       = $medians
            spreads       = $spreads
            workDone      = $lastWorkDone
        }) $(if ($ok) { 0 } else { 1 })
    }

    "ink-perf" {
        $appExe = Get-AppExePath $Configuration
        if (-not (Test-Path $appExe)) {
            Write-JsonResult ([ordered]@{
                command = "ink-perf"
                ok      = $false
                error   = "UNotes.App.exe not found at $appExe. Run: verify-unotes.ps1 build -Configuration $Configuration"
            }) 1
        }

        if (-not (Test-Path $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }

        function Get-InkPerfMedian([double[]]$Values) {
            if ($null -eq $Values -or $Values.Length -eq 0) { return 0.0 }
            $sorted = $Values | Sort-Object
            $mid = [int][math]::Floor($sorted.Length / 2)
            if ($sorted.Length % 2 -eq 1) {
                return [double]$sorted[$mid]
            }
            return ([double]$sorted[$mid - 1] + [double]$sorted[$mid]) / 2.0
        }

        $metricNames = @(
            "inputToPresentP50Ms",
            "inputToPresentP95Ms",
            "inputToPresentP99Ms",
            "wetFramePrepShortStrokeP99Ms",
            "wetFramePrepLongStrokeP99Ms",
            "drawEndCommitP95Ms",
            "drawEndCommitP99Ms",
            "panZoomFrameP95Ms",
            "panZoomFrameP99Ms",
            "panZoomMaxFrameMs",
            "droppedFrames120HzPct",
            "droppedFrames60HzPct",
            "eraseFrameP95Ms",
            "eraseFrameP99Ms",
            "steadyWorkingSetMb",
            "peakWorkingSetMb",
            "residentVramMb"
        )

        $samples = @{}
        foreach ($m in $metricNames) {
            $samples[$m] = New-Object System.Collections.Generic.List[double]
        }

        $totalErrors = 0
        $completedRuns = 0
        $lastWorkDone = $null
        $timeoutMs = 90000

        for ($r = 1; $r -le $Runs; $r++) {
            $diagPath = Join-Path $StateDir "ink-perf-$Configuration-run$r.diag.json"
            if (Test-Path $diagPath) { Remove-Item $diagPath -Force }

            $argsList = @("--ink-perf-bench", "--diagnostics-out", $diagPath)
            $proc = Start-Process -FilePath $appExe -ArgumentList $argsList -PassThru
            Save-TrackedPid $proc.Id

            $exited = $proc.WaitForExit($timeoutMs)
            if (-not $exited) {
                try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {}
                $totalErrors++
                continue
            }

            if ($proc.ExitCode -ne 0 -or -not (Test-Path $diagPath)) {
                $totalErrors++
                if (-not $KeepArtifacts -and (Test-Path $diagPath)) {
                    Remove-Item $diagPath -Force -ErrorAction SilentlyContinue
                }
                continue
            }

            $diag = Get-Content $diagPath -Raw | ConvertFrom-Json
            if (-not $KeepArtifacts) {
                Remove-Item $diagPath -Force -ErrorAction SilentlyContinue
            }

            $runErrors = [int]$diag.errorCount
            $totalErrors += $runErrors
            $completedRuns++
            $lastWorkDone = $diag.workDone

            foreach ($m in $metricNames) {
                $samples[$m].Add([double]$diag.$m)
            }
        }

        $medians = [ordered]@{}
        $spreads = [ordered]@{}
        foreach ($m in $metricNames) {
            $vals = $samples[$m].ToArray()
            if ($vals.Length -gt 0) {
                $sorted = $vals | Sort-Object
                $medians[$m] = [math]::Round((Get-InkPerfMedian $vals), 2)
                $spreads[$m] = [ordered]@{
                    min = [math]::Round([double]$sorted[0], 2)
                    max = [math]::Round([double]$sorted[$sorted.Length - 1], 2)
                }
            } else {
                $medians[$m] = 0.0
                $spreads[$m] = [ordered]@{ min = 0.0; max = 0.0 }
            }
        }

        $ok = ($completedRuns -eq $Runs) -and ($totalErrors -eq 0)

        Write-JsonResult ([ordered]@{
            command       = "ink-perf"
            configuration = $Configuration
            ok            = $ok
            runs          = $completedRuns
            requestedRuns = $Runs
            errorCount    = $totalErrors
            medians       = $medians
            spreads       = $spreads
            workDone      = $lastWorkDone
        }) $(if ($ok) { 0 } else { 1 })
    }

    "cleanup" {
        $stopped = @()
        $removed = @()
        if (Test-Path $PidFile) {
            foreach ($p in (Read-TrackedPids)) {
                $proc = Get-Process -Id $p -ErrorAction SilentlyContinue
                if ($proc -and $proc.ProcessName -like "UNotes*") {
                    if ($DryRun) {
                        $stopped += "would-stop:$p"
                    } else {
                        Stop-Process -Id $p -Force -ErrorAction SilentlyContinue
                        $stopped += "stopped:$p"
                    }
                }
            }
        }
        if (Test-Path $StateDir) {
            if ($DryRun) {
                $removed += "would-remove:$StateDir"
            } else {
                Remove-Item $StateDir -Recurse -Force -ErrorAction SilentlyContinue
                $removed += "removed:$StateDir"
            }
        }

        Write-JsonResult ([ordered]@{
            command = "cleanup"
            dryRun  = [bool]$DryRun
            ok      = $true
            stopped = $stopped
            removed = $removed
        }) 0
    }

    default {
        Write-JsonResult ([ordered]@{
            command = $Command
            ok      = $false
            error   = "Unknown command '$Command'. Run 'verify-unotes.ps1 --help' for valid commands."
        }) 2
    }
}
