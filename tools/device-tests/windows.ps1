<#
.SYNOPSIS
	Builds the device-test app for Windows and runs its tests, one category per process.

.DESCRIPTION
	Windows does not use XHarness: the app is its own headless runner (the runner's HeadlessRunner/windows), as in
	dotnet/maui and CommunityToolkit.Maui:
	  DisplayBook.DeviceTests.exe "<results.xml>" -1        writes the test categories to devicetestcategories.txt
	  DisplayBook.DeviceTests.exe "<results.xml>" <index>   runs that category and writes <results>_<Category>.xml
	Each category runs in a process of its own, so one that crashes the app (a WinUI access violation in pull-to-refresh
	once took the whole run down) costs only that category, which is then retried once. Its log, <results>_<Category>.log
	(written through at once), names the last test that started.

	Exit codes: 0 passed, 1 test failures, 4 app not built, 70 timed out, 71 build failure, 80 app crash,
	94 no results or no tests ran.

.EXAMPLE
	.\tools\device-tests\windows.ps1

.EXAMPLE
	.\tools\device-tests\windows.ps1 -TestFilter 'Category=LibraryPage' -NoBuild
#>
[CmdletBinding()]
param(
	[string] $Configuration = 'Debug',

	# Defaults to artifacts\device-tests\windows.
	[string] $Results,

	# 'Category=<name>[,<name>]' runs those categories, 'SkipCategories=<name>[,<name>]' all others. Empty runs all.
	[string] $TestFilter = $env:TEST_FILTER,

	[switch] $NoBuild,

	# Seconds one category may run before its process is killed.
	[int] $TimeoutSeconds = 600,

	# Launches of a category whose app crashes or hangs, before the category fails.
	[int] $Attempts = 2,

	# With both set, each category runs under dotnet-coverage and writes <CoverageDirectory>\device-windows-<Category>-<attempt>.xml.
	# A category that crashes on every attempt under the profiler then runs once more without coverage: if that
	# passes, the run passes with a warning that its coverage is partial (the profiler keeps what it collected before
	# each crash).
	[string] $CoverageSettings,
	[string] $CoverageDirectory
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'device-tests-shared.ps1')

$framework = "$(Get-NetVersion)-windows10.0.19041.0"
if (-not $Results) {
	$Results = Join-Path $script:RepoRoot 'artifacts\device-tests\windows'
}

if (-not $NoBuild -and -not (Invoke-DeviceTestBuild -Framework $framework -Configuration $Configuration)) {
	exit 71
}

$targetPath = (dotnet msbuild $script:DeviceTestProject "-p:TargetFramework=$framework" "-p:Configuration=$Configuration" -getProperty:TargetPath).Trim()
$app = [IO.Path]::ChangeExtension($targetPath, '.exe')
if (-not (Test-Path -LiteralPath $app)) {
	Write-Error "$app not found. Build it first (leave out -NoBuild)." -ErrorAction Continue
	exit 4
}

Initialize-DeviceTestResultsDirectory -Path $Results
$resultsFile = Join-Path $Results 'results.xml'

# Starts the app and waits for it; returns 'exited' or 'timeout'.
function Start-DeviceTestApp {
	param([string[]] $Arguments, [string] $CoverageOutput)

	$quoted = @($Arguments | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } }) -join ' '
	if ($CoverageOutput) {
		Push-Location $script:RepoRoot
		try {
			$job = Start-Job -ScriptBlock {
				param($root, $settings, $output, $app, $quoted)
				Set-Location $root
				dotnet dotnet-coverage collect --settings $settings --output-format xml --output $output "`"$app`" $quoted" | Out-Null
			} -ArgumentList $script:RepoRoot, $CoverageSettings, $CoverageOutput, $app, $quoted
		} finally {
			Pop-Location
		}
		if (-not (Wait-Job $job -Timeout $TimeoutSeconds)) {
			Get-Process -Name 'DisplayBook.DeviceTests' -ErrorAction SilentlyContinue | Stop-Process -Force
			Stop-Job $job; Remove-Job $job -Force
			return 'timeout'
		}
		Remove-Job $job -Force
		return 'exited'
	}

	$process = Start-Process -FilePath $app -ArgumentList $quoted -PassThru
	if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
		$process | Stop-Process -Force
		return 'timeout'
	}
	return 'exited'
}

Write-DeviceTestHeader 'Listing the test categories'
Start-DeviceTestApp -Arguments @($resultsFile, '-1') | Out-Null
$categoriesFile = Join-Path $Results 'devicetestcategories.txt'
if (-not (Test-Path -LiteralPath $categoriesFile)) {
	Write-Error 'The app wrote no devicetestcategories.txt.' -ErrorAction Continue
	exit 94
}
$categories = @(Get-Content -LiteralPath $categoriesFile | Where-Object { $_ })

$selected = $categories
if ($TestFilter -match '^\s*Category=(.+)$') {
	$wanted = @($Matches[1] -split ',' | ForEach-Object { $_.Trim() })
	$unknown = @($wanted | Where-Object { $categories -notcontains $_ })
	if ($unknown.Count -gt 0) {
		Write-Error "No tests in category $($unknown -join ', ')." -ErrorAction Continue
		exit 94
	}
	$selected = @($categories | Where-Object { $wanted -contains $_ })
} elseif ($TestFilter -match '^\s*SkipCategories=(.+)$') {
	$skip = @($Matches[1] -split ',' | ForEach-Object { $_.Trim() })
	$selected = @($categories | Where-Object { $skip -notcontains $_ })
} elseif ($TestFilter) {
	Write-Error "Unsupported TestFilter '$TestFilter': use Category=<name> or SkipCategories=<name>." -ErrorAction Continue
	exit 3
}

$coverage = [bool]($CoverageSettings -and $CoverageDirectory)
$problem = 0
foreach ($category in $selected) {
	$index = [array]::IndexOf($categories, $category)
	$categoryResults = Join-Path $Results "results_$category.xml"
	$launches = $Attempts + $(if ($coverage) { 1 } else { 0 })
	for ($attempt = 1; $attempt -le $launches; $attempt++) {
		$withCoverage = $coverage -and $attempt -le $Attempts
		Write-DeviceTestHeader "Running $category (attempt $attempt$(if ($coverage -and -not $withCoverage) { ', without coverage' }))"
		$coverageOutput = if ($withCoverage) { Join-Path $CoverageDirectory "device-windows-$category-$attempt.xml" } else { $null }
		$outcome = Start-DeviceTestApp -Arguments @($resultsFile, [string]$index) -CoverageOutput $coverageOutput
		# The app creates the results file when the run starts and fills it at the end, so a crash leaves it empty.
		if ($outcome -eq 'exited' -and (Test-DeviceTestResultFile -Path $categoryResults)) {
			if ($coverage -and -not $withCoverage) {
				Write-Warning "$category passes, but crashed under coverage on every attempt; its coverage is partial."
			}
			break
		}

		$log = Join-Path $Results "results_$category.log"
		$lastStarted = if (Test-Path -LiteralPath $log) { @(Select-String -LiteralPath $log -Pattern '\[STRT\]' | Select-Object -Last 1 | ForEach-Object { $_.Line.Trim() }) } else { @() }
		$what = if ($outcome -eq 'timeout') { "timed out after $TimeoutSeconds s" } else { 'exited without results (crashed)' }
		Write-Warning "$category $what on attempt $attempt.$(if ($lastStarted) { " Last test started: $lastStarted" })"
		Remove-Item -LiteralPath $categoryResults -ErrorAction SilentlyContinue
		# The next launch writes a new log; this one is the record of the crash.
		if (Test-Path -LiteralPath $log) {
			Move-Item -LiteralPath $log -Destination (Join-Path $Results "results_$category-attempt$attempt.log") -Force
		}
		if ($attempt -eq $launches) {
			$problem = if ($outcome -eq 'timeout') { 70 } else { 80 }
		}
	}
}

$verdict = Get-DeviceTestExitCode -Directory $Results -Platform 'Windows'
if ($verdict -eq 0 -and $problem -ne 0) {
	$verdict = $problem
}
exit $verdict
