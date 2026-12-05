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
  [int]$TimeoutSec = 1800,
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

# Unity's runner runs [Explicit] tests in an unfiltered run, so a whole run excludes the measurement fixtures by name:
# a leading "!" makes a -testFilter regex exclude what it matches, and this one matches the methods of a fixture whose
# name ends in Benchmark.
if (-not $Filter) { $Filter = '!Benchmark\.\w+(\(|$)'; Write-Host '[test] whole run: fixtures named *Benchmark left out' }

$before = @(& git -C $root status --porcelain --untracked-files=all)

# A test run that is also the project's first import finds none of the package's localization files, so a fresh
# project is imported by an Editor run of its own first.
if (-not (Test-Path -LiteralPath (Join-Path $project 'Library'))) {
  Write-Host "[test] first import of $project"
  $import = Start-Process -FilePath $Unity -ArgumentList @('-batchmode', '-quit', '-projectPath', "`"$project`"", '-logFile', "`"$(Join-Path $out "import-$stamp.log")`"") -PassThru -NoNewWindow
  if (-not $import.WaitForExit($TimeoutSec * 1000)) { $import.Kill($true); Write-Host "[test] FAIL: the first import did not finish within $TimeoutSec s"; exit 3 }
}

$unityArgs = @('-batchmode', '-projectPath', "`"$project`"", '-runTests', '-testPlatform', 'EditMode',
               '-assemblyNames', $assembly, '-testFilter', "`"$Filter`"", '-testResults', "`"$results`"", '-logFile', "`"$log`"")
Write-Host "[test] Unity $version on $project"
$process = Start-Process -FilePath $Unity -ArgumentList $unityArgs -PassThru -NoNewWindow
if (-not $process.WaitForExit($TimeoutSec * 1000)) {
  $process.Kill($true)
  Write-Host "[test] FAIL: no result within $TimeoutSec s; the Editor log is $log"
  exit 3
}

# Unity writes a .meta beside every new file in a package installed from disk. An uncommitted one gets a fresh GUID in
# the next project that imports the package, so name them.
$new = @(@(& git -C $root status --porcelain --untracked-files=all) | Where-Object { $_ -notin $before })
if ($new.Count -gt 0) { Write-Warning ("the run wrote into this tree; commit any .meta among these so its GUID holds:`n  " + ($new -join "`n  ")) }

if (-not (Test-Path -LiteralPath $results)) {
  Write-Host "[test] FAIL: Unity exited $($process.ExitCode) without writing results; a compile error stops a run before its tests. The Editor log is $log"
  exit 2
}
$run = ([xml](Get-Content -LiteralPath $results -Raw)).'test-run'
$total, $passed, $failed, $skipped, $inconclusive = 'total', 'passed', 'failed', 'skipped', 'inconclusive' | ForEach-Object { [int]$run.$_ }
Write-Host "[test] $passed of $total passed, $failed failed, $skipped skipped, $inconclusive inconclusive; results $results"
if ($total -eq 0) { Write-Host "[test] FAIL: no test ran; the filter matched nothing or $assembly did not compile. The Editor log is $log"; exit 2 }
if ($failed -gt 0) { exit 2 }
if (($skipped + $inconclusive) -gt 0 -and -not $AllowSkips) { Write-Host '[test] FAIL: a skipped or inconclusive test is not a pass; -AllowSkips accepts them.'; exit 6 }
if ($passed + $skipped + $inconclusive -ne $total) { Write-Host '[test] FAIL: the counts do not add up to the total.'; exit 2 }
exit 0
