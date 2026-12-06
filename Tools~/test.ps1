#requires -Version 7
<#
  Runs this package's EditMode tests headless in TestProject~, the test project in this repo, and exits 0 only
  when the run completed with at least one test and every test passed. A skipped or inconclusive test fails the
  run unless -AllowSkips.

  TestProject~ installs the package from this working tree, lists it in `testables`, and holds in its Assets the
  order probes the plugin tests need. It installs the VRChat packages its vpm-manifest.json locks with vrc-get,
  which needs the bd_ listing (https://vpm.nadena.dev/vpm.json) for NDMF and Modular Avatar. The Unity Editor is
  the version in TestProject~/ProjectSettings/ProjectVersion.txt, found under Unity Hub's default folder unless
  -Unity names its executable. The project must not be open in an Editor while this runs.

  A whole run, one without -Filter, leaves out every fixture whose name ends in Benchmark: those are measurements,
  not checks. Run one on purpose with -Filter naming it.

  The results and the Editor log are written to TestProject~/TestResults/. This folder ends in "~", so Unity never
  imports it into a project that installs the package.
#>
[CmdletBinding()]
param(
  [string]$Filter = '',
  [string]$Unity = '',
  [ValidateRange(1, 86400)][int]$TimeoutSec = 1800,
  [switch]$AllowSkips
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'TestProject~'
$assembly = 'Ryan6VRC.MeshOptimizer.Tests'

$version = (Select-String -LiteralPath (Join-Path $project 'ProjectSettings/ProjectVersion.txt') -Pattern '^m_EditorVersion: (\S+)').Matches[0].Groups[1].Value
if (-not $Unity) { $Unity = Join-Path $env:ProgramFiles "Unity/Hub/Editor/$version/Editor/Unity.exe" }
if (-not (Test-Path -LiteralPath $Unity)) { Write-Error "no Unity $version at '$Unity'; install it through Unity Hub or pass -Unity <path to Unity.exe>."; exit 1 }
if (-not (Get-Command vrc-get -ErrorAction SilentlyContinue)) { Write-Error 'vrc-get is not on PATH; install it from https://github.com/vrc-get/vrc-get.'; exit 1 }

& vrc-get resolve --project $project
if ($LASTEXITCODE -ne 0) { Write-Error "vrc-get could not install TestProject~'s VRChat packages; add the bd_ listing with 'vrc-get repo add https://vpm.nadena.dev/vpm.json'."; exit 1 }

$out = Join-Path $project 'TestResults'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$results = Join-Path $out "results-$stamp.xml"
$log = Join-Path $out "editor-$stamp.log"

# Runs the Editor with each argument passed as it is, and returns its exit code, or $null when it was killed at the
# timeout.
function Invoke-Unity([string[]]$arguments) {
  $start = [Diagnostics.ProcessStartInfo]::new($Unity)
  $start.UseShellExecute = $false
  foreach ($a in $arguments) { $start.ArgumentList.Add($a) }
  $process = [Diagnostics.Process]::Start($start)
  if (-not $process.WaitForExit($TimeoutSec * 1000)) { $process.Kill($true); return $null }
  return $process.ExitCode
}

# Unity's runner runs [Explicit] tests in an unfiltered run, so a whole run excludes the measurement fixtures by name:
# a leading "!" makes a -testFilter regex exclude what it matches, and this one matches the methods of a fixture whose
# name ends in Benchmark.
if (-not $Filter) { $Filter = '!Benchmark\.\w+(\(|$)'; Write-Host '[test] whole run: fixtures named *Benchmark left out' }

$before = @(& git -C $root status --porcelain --untracked-files=all)

# A test run that is also the project's first import finds none of the package's localization files, so the project
# is imported by an Editor run of its own until one has finished, which the marker records.
$imported = Join-Path $project 'Library/mesh-optimizer-imported'
if (-not (Test-Path -LiteralPath $imported)) {
  Write-Host "[test] first import of $project"
  $importLog = Join-Path $out "import-$stamp.log"
  $code = Invoke-Unity @('-batchmode', '-quit', '-projectPath', $project, '-logFile', $importLog)
  if ($null -eq $code) { Write-Host "[test] FAIL: the first import did not finish within $TimeoutSec s; its log is $importLog"; exit 3 }
  if ($code -ne 0) { Write-Host "[test] FAIL: the first import exited $code; its log is $importLog"; exit 3 }
  New-Item -ItemType File -Force -Path $imported | Out-Null
}

Write-Host "[test] Unity $version on $project"
$code = Invoke-Unity @('-batchmode', '-projectPath', $project, '-runTests', '-testPlatform', 'EditMode',
                       '-assemblyNames', $assembly, '-testFilter', $Filter, '-testResults', $results, '-logFile', $log)
if ($null -eq $code) { Write-Host "[test] FAIL: no result within $TimeoutSec s; the Editor log is $log"; exit 3 }

# Unity writes a .meta beside every new file in a package installed from disk. An uncommitted one gets a fresh GUID in
# the next project that imports the package, so name them.
$new = @(@(& git -C $root status --porcelain --untracked-files=all) | Where-Object { $_ -notin $before })
if ($new.Count -gt 0) { Write-Warning ("the run wrote into this tree; commit any .meta among these so its GUID holds:`n  " + ($new -join "`n  ")) }

if (-not (Test-Path -LiteralPath $results)) {
  Write-Host "[test] FAIL: Unity exited $code without writing results; a compile error stops a run before its tests. The Editor log is $log"
  exit 2
}
$run = ([xml](Get-Content -LiteralPath $results -Raw)).'test-run'
$total, $passed, $failed, $skipped, $inconclusive = 'total', 'passed', 'failed', 'skipped', 'inconclusive' | ForEach-Object { [int]$run.$_ }
Write-Host "[test] $passed of $total passed, $failed failed, $skipped skipped, $inconclusive inconclusive; run $($run.result), Unity exited $code; results $results"
if ($total -eq 0) { Write-Host "[test] FAIL: no test ran; the filter matched nothing or $assembly did not compile. The Editor log is $log"; exit 2 }
if ($failed -gt 0) { exit 2 }
if (($skipped + $inconclusive) -gt 0 -and -not $AllowSkips) { Write-Host '[test] FAIL: a skipped or inconclusive test is not a pass; -AllowSkips accepts them.'; exit 6 }
if ($passed + $skipped + $inconclusive -ne $total) { Write-Host '[test] FAIL: the counts do not add up to the total.'; exit 2 }
# The counts come from the outcomes recorded, so a run that stopped early can still add up. Unity exits 0 when every
# test passed and 2 when a test failed or was inconclusive; anything else, or a run whose result is not a pass, failed.
$skipsOnly = $AllowSkips -and ($skipped + $inconclusive) -gt 0
if (-not ($code -eq 0 -or ($code -eq 2 -and $skipsOnly)) -or "$($run.result)" -like 'Failed*') {
  Write-Host "[test] FAIL: Unity exited $code and the run's result is $($run.result); the Editor log is $log"
  exit 2
}
exit 0
