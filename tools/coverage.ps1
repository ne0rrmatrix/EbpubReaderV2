<#
.SYNOPSIS
	Runs the unit tests and the Windows device tests under dotnet-coverage, and the reader's browser
	tests under Chromium's JavaScript coverage, and writes the reports SonarCloud reads.

.DESCRIPTION
	Output, under artifacts/coverage/:
	  coverage.xml          merged report, Visual Studio XML format (pass to SonarCloud as
	                        sonar.cs.vscoveragexml.reportsPaths)
	  unit.xml              DisplayBook.Tests only
	  device-windows-*.xml  DisplayBook.DeviceTests on Windows only, one per test category and attempt
	  reader-js/lcov.info   EpubText.js, from tests/DisplayBook.ReaderTests (pass to SonarCloud as
	                        sonar.javascript.lcov.reportPaths)

	The device tests run through tools/device-tests/windows.ps1, one test category per app process, each
	under dotnet-coverage. A category whose app crashes (the library page tests used to, through a WinUI
	pull-to-refresh bug, see docs/testing.md) is launched again, up to three times, and coverage from every
	attempt (the profiler keeps what it collected before the crash) is merged. If it crashes every time, the category runs once more without
	coverage to prove its tests pass, with a warning. A failing test fails the run. Coverage from
	Android/iOS/Mac Catalyst device runs is not collected; their platform-specific code is not part of a
	Windows analysis anyway.

.PARAMETER SkipDeviceTests
	Skip the Windows device tests.

.PARAMETER SkipReaderTests
	Skip the reader's browser tests (they need Node.js).

.EXAMPLE
	./tools/coverage.ps1
#>
[CmdletBinding()]
param(
	[switch] $SkipDeviceTests,
	[switch] $SkipReaderTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path $PSScriptRoot -Parent
$settings = Join-Path $PSScriptRoot 'dotnet-coverage.settings.xml'
$output = Join-Path $root 'artifacts/coverage'
$unitProject = Join-Path $root 'tests/DisplayBook.Tests/DisplayBook.Tests.csproj'
$readerTests = Join-Path $root 'tests/DisplayBook.ReaderTests'
$configuration = 'Debug'

function Invoke-Checked {
	# Its job is to show progress in the console, so Write-Host is what it should use.
	[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console progress output.')]
	param([string] $description, [scriptblock] $command)

	Write-Host "==> $description" -ForegroundColor Cyan
	& $command
	if ($LASTEXITCODE -ne 0) {
		throw "$description failed with exit code $LASTEXITCODE."
	}
}

Push-Location $root
try {
	Invoke-Checked 'Restoring local tools' { dotnet tool restore }
	if (Test-Path $output) {
		Remove-Item $output -Recurse -Force
	}
	New-Item -ItemType Directory -Path $output | Out-Null
	$reports = @()

	$unitReport = Join-Path $output 'unit.xml'
	Invoke-Checked 'Building unit tests' { dotnet build $unitProject -c $configuration }
	Invoke-Checked 'Running unit tests under coverage' {
		dotnet dotnet-coverage collect --settings $settings --output-format xml --output $unitReport `
			"dotnet test `"$unitProject`" -c $configuration --no-build"
	}
	$reports += $unitReport

	if (-not $SkipDeviceTests) {
		Invoke-Checked 'Running Windows device tests under coverage' {
			& (Join-Path $PSScriptRoot 'device-tests/windows.ps1') -Configuration $configuration `
				-Results (Join-Path $output 'device-test-results') -Attempts 3 `
				-CoverageSettings $settings -CoverageDirectory $output
		}
		$reports += @(Get-ChildItem $output -Filter 'device-windows-*.xml' | ForEach-Object FullName)
	}

	$merged = Join-Path $output 'coverage.xml'
	Invoke-Checked 'Merging coverage' {
		dotnet dotnet-coverage merge --output-format xml --output $merged @reports
	}

	# Line totals, so a run that silently collected nothing is obvious.
	[xml] $report = Get-Content $merged
	$modules = @($report.results.modules.module)
	$covered = ($modules | Measure-Object -Property lines_covered -Sum).Sum
	$partial = ($modules | Measure-Object -Property lines_partially_covered -Sum).Sum
	$notCovered = ($modules | Measure-Object -Property lines_not_covered -Sum).Sum
	$total = $covered + $partial + $notCovered
	if ($total -eq 0) {
		throw 'The merged report contains no app code. Check tools/dotnet-coverage.settings.xml.'
	}

	if (-not $SkipReaderTests) {
		Push-Location $readerTests
		try {
			Invoke-Checked 'Installing reader test packages' { npm ci --no-audit --no-fund }
			Invoke-Checked 'Installing Chromium for the reader tests' { npx playwright install chromium }
			Invoke-Checked 'Running reader tests under coverage' { npx playwright test }
		}
		finally {
			Pop-Location
		}
	}

	Write-Host ''
	Write-Host ('Line coverage: {0:P1} ({1} of {2} lines, {3} partially)' -f (($covered + $partial) / $total), $covered, $total, $partial) -ForegroundColor Green
	Write-Host "Report: $merged"
	$readerReport = Join-Path $output 'reader-js/lcov.info'
	if (Test-Path $readerReport) {
		$lines = @(Get-Content $readerReport | Where-Object { $_ -like 'DA:*' })
		$hit = @($lines | Where-Object { $_ -notmatch ',0$' }).Count
		Write-Host ('EpubText.js line coverage: {0:P1} ({1} of {2} lines)' -f ($hit / [math]::Max(1, $lines.Count)), $hit, $lines.Count) -ForegroundColor Green
		Write-Host "Report: $readerReport"
	}
}
finally {
	Pop-Location
}
