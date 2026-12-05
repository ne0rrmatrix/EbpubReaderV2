<#
Shared by the device-test scripts in this folder (windows.ps1, android.ps1, apple.ps1). Dot-source it.

The scripts follow CommunityToolkit.Maui's eng/devices (which mirrors dotnet/maui's eng/devices): the device-test app
is dotnet/maui's runner (tests/DisplayBook.DeviceTests.Runners), XHarness starts it on Android, iOS and Mac Catalyst,
and on Windows the app is its own headless runner. Every platform writes xUnit v2 XML, and the results decide the
verdict, not the runner's exit code: XHarness reports success for some crashes, and the Windows app ends itself with
exit code -1.

Exit codes use XHarness's vocabulary on every platform: 0 passed, 1 test failures, 3 invalid arguments, 4 app not
built, 70 timed out, 71 build or script failure, 80 app crash, 94 no results or no tests ran.
#>

Set-StrictMode -Version Latest

# Forward slashes: pwsh on macOS and Linux (the CI's Android and Apple jobs) doesn't read a backslash as a separator.
$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$script:DeviceTestProject = Join-Path $script:RepoRoot 'tests/DisplayBook.DeviceTests/DisplayBook.DeviceTests.csproj'
$script:DeviceTestApplicationId = 'com.ahdf.displaybook.devicetests'

function Get-NetVersion {
	[xml] $props = Get-Content (Join-Path $script:RepoRoot 'Directory.Build.props')
	return [string]@($props.Project.PropertyGroup | Where-Object { $_['NetVersion'] } | Select-Object -First 1)[0].NetVersion
}

function Write-DeviceTestHeader {
	[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console progress output.')]
	param([string] $Text)

	Write-Host "==> $Text" -ForegroundColor Cyan
}

function Invoke-DeviceTestBuild {
	[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console progress output.')]
	param([string] $Framework, [string] $Configuration, [string[]] $Property = @())

	Write-DeviceTestHeader "Building the device-test app ($Framework, $Configuration)"
	$arguments = @('build', $script:DeviceTestProject, '-f', $Framework, '-c', $Configuration) + @($Property | ForEach-Object { "-p:$_" })
	& dotnet @arguments | Out-Host
	if ($LASTEXITCODE -ne 0) {
		Write-Host "The build failed (exit code $LASTEXITCODE)." -ForegroundColor Red
		return $false
	}

	return $true
}

# True when $Path is a complete xUnit v2 results file. A runner that crashes can leave an empty or partly written one.
function Test-DeviceTestResultFile {
	param([string] $Path)

	if (-not (Test-Path -LiteralPath $Path -PathType Leaf) -or (Get-Item -LiteralPath $Path).Length -eq 0) {
		return $false
	}
	try {
		[xml] $xml = Get-Content -LiteralPath $Path -Raw
	} catch {
		return $false
	}
	return $null -ne $xml -and $null -ne $xml.SelectSingleNode('/assemblies')
}

# Reads every xUnit v2 results file in $Directory (recursively): testResults.xml (Android), xunit-test-*.xml (iOS and
# Mac Catalyst) and results*.xml (Windows). XHarness's own vsts-*.xml is not the runner's and is left out.
function Get-DeviceTestResult {
	param([string] $Directory)

	$files = @(Get-ChildItem -LiteralPath $Directory -Recurse -File -Filter '*.xml' -ErrorAction SilentlyContinue |
		Where-Object { $_.Name -notlike 'vsts-*' -and $_.Name -ne 'devicetestcategories.xml' })
	$total = 0; $passed = 0; $failed = 0; $skipped = 0
	$failures = [Collections.Generic.List[string]]::new()
	$read = [Collections.Generic.List[string]]::new()
	foreach ($file in $files) {
		if (-not (Test-DeviceTestResultFile -Path $file.FullName)) {
			continue
		}
		[xml] $xml = Get-Content -LiteralPath $file.FullName -Raw

		$read.Add($file.FullName)
		foreach ($assembly in $xml.SelectNodes('/assemblies/assembly')) {
			$total += [int]$assembly.total; $passed += [int]$assembly.passed; $failed += [int]$assembly.failed; $skipped += [int]$assembly.skipped
		}
		foreach ($test in $xml.SelectNodes('//test[@result="Fail"]')) {
			$message = [string]$test.SelectSingleNode('failure/message').InnerText
			$failures.Add("$($test.name): $(($message -split "`n")[0].Trim())")
		}
	}

	return [pscustomobject]@{ Files = $read; Total = $total; Passed = $passed; Failed = $failed; Skipped = $skipped; Failures = $failures }
}

# The verdict of a run from its results: 1 when a test failed, 94 when there are no results or no tests ran, else 0.
function Get-DeviceTestExitCode {
	[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console progress output.')]
	param([string] $Directory, [string] $Platform)

	$result = Get-DeviceTestResult -Directory $Directory
	if ($result.Files.Count -eq 0) {
		Write-Host "$($Platform): no test results were written to $Directory." -ForegroundColor Red
		return 94
	}

	Write-Host "$($Platform): Total=$($result.Total), Passed=$($result.Passed), Failed=$($result.Failed), Skipped=$($result.Skipped)"
	foreach ($failure in $result.Failures) {
		Write-Host "  [FAIL] $failure" -ForegroundColor Red
	}
	if ($result.Failed -gt 0) {
		return 1
	}
	if ($result.Total -eq 0) {
		Write-Host "$($Platform): no tests ran." -ForegroundColor Red
		return 94
	}

	return 0
}

function Initialize-DeviceTestResultsDirectory {
	param([string] $Path)

	if (Test-Path -LiteralPath $Path) {
		Remove-Item -LiteralPath $Path -Recurse -Force
	}
	New-Item -ItemType Directory -Path $Path -Force | Out-Null
}

# Runs xharness from the repository root, where the tool manifest is and whose NuGet.config maps it to the dotnet-eng feed.
function Invoke-XHarness {
	[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console progress output.')]
	param([string[]] $Arguments)

	Push-Location $script:RepoRoot
	try {
		& dotnet tool restore | Out-Null
		Write-Host "dotnet xharness $($Arguments -join ' ')"
		& dotnet xharness @Arguments | Out-Host
		return $LASTEXITCODE
	} finally {
		Pop-Location
	}
}
