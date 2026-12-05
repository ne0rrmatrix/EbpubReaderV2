<#
.SYNOPSIS
	Builds the device-test app for Android and runs its tests on a connected device or a booted emulator, with XHarness.

.DESCRIPTION
	As CommunityToolkit.Maui's eng/devices/android.ps1 (and dotnet/maui's android.cake):
	'dotnet build -f <tfm> -p:EmbedAssembliesIntoApk=true', then 'xharness android test --app --package-name
	--instrumentation <ApplicationId>.TestInstrumentation --device-arch'. The runner's source generator declares the
	instrumentation, which runs the tests in the headless runner's test activity and writes testResults.xml, which
	XHarness copies into the results folder. The results decide the exit code (see device-tests-shared.ps1).

	Exit codes: 0 passed, 1 test failures, 4 app not built, 71 build failure, 94 no results or no tests ran, and
	XHarness's own codes (7x, 8x) when it fails to install or run the app.

.EXAMPLE
	.\tools\device-tests\android.ps1

.EXAMPLE
	.\tools\device-tests\android.ps1 -TestFilter 'Category=ReaderPage' -DeviceId emulator-5554
#>
[CmdletBinding()]
param(
	[string] $Configuration = 'Debug',

	# Defaults to artifacts\device-tests\android.
	[string] $Results,

	# 'Category=<name>' or 'SkipCategories=<name>[,<name>]', passed to the runner. Empty runs every test.
	[string] $TestFilter = $env:TEST_FILTER,

	[switch] $NoBuild,

	# The adb serial of the device. Defaults to the only connected one.
	[string] $DeviceId,

	[string] $Timeout = '00:45:00',
	[string] $LaunchTimeout = '00:10:00'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'device-tests-shared.ps1')

$framework = "$(Get-NetVersion)-android"
if (-not $Results) {
	$Results = Join-Path $script:RepoRoot 'artifacts/device-tests/android'
}

# The Android SDK's adb; XHarness is pointed at it too (ADB_EXE_PATH), so it doesn't start a bundled adb that would
# restart the adb server.
$adbName = if ($IsWindows -or $env:OS -eq 'Windows_NT') { 'adb.exe' } else { 'adb' }
$sdkCandidates = @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT,
	$(if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Android/Sdk' }),
	$(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Android/android-sdk' }),
	$(if ($env:HOME) { Join-Path $env:HOME 'Library/Android/sdk' })) | Where-Object { $_ }
$adb = $sdkCandidates | ForEach-Object { Join-Path $_ (Join-Path 'platform-tools' $adbName) } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $adb) {
	Write-Error 'adb not found: set ANDROID_HOME to the Android SDK.' -ErrorAction Continue
	exit 3
}
$env:ADB_EXE_PATH = $adb

if (-not $DeviceId) {
	$devices = @(& $adb devices | Select-Object -Skip 1 | Where-Object { $_ -match '\tdevice$' } | ForEach-Object { ($_ -split '\t')[0] })
	if ($devices.Count -ne 1) {
		Write-Error "Expected one connected Android device or emulator, found $($devices.Count); pass -DeviceId." -ErrorAction Continue
		exit 3
	}
	$DeviceId = $devices[0]
}
$abi = (& $adb -s $DeviceId shell getprop ro.product.cpu.abi).Trim()

# EmbedAssembliesIntoApk: a Debug build otherwise relies on Fast Deployment, which XHarness's plain adb install doesn't do.
if (-not $NoBuild -and -not (Invoke-DeviceTestBuild -Framework $framework -Configuration $Configuration -Property 'EmbedAssembliesIntoApk=true')) {
	exit 71
}

$binDirectory = Join-Path (Split-Path $script:DeviceTestProject) "bin/$Configuration/$framework"
$apk = Get-ChildItem -LiteralPath $binDirectory -Recurse -File -Filter "$script:DeviceTestApplicationId-Signed.apk" -ErrorAction SilentlyContinue |
	Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
if (-not $apk) {
	Write-Error "$script:DeviceTestApplicationId-Signed.apk not found under $binDirectory. Build it first (leave out -NoBuild)." -ErrorAction Continue
	exit 4
}

Initialize-DeviceTestResultsDirectory -Path $Results
Write-DeviceTestHeader "Testing on $DeviceId ($abi)"
$arguments = @(
	'android', 'test',
	"--app=$($apk.FullName)",
	"--package-name=$script:DeviceTestApplicationId",
	"--instrumentation=$script:DeviceTestApplicationId.TestInstrumentation",
	"--device-id=$DeviceId",
	"--device-arch=$abi",
	"--output-directory=$Results",
	"--timeout=$Timeout",
	"--launch-timeout=$LaunchTimeout",
	'--verbosity=Debug'
)
if ($TestFilter) {
	$arguments += "--arg=TestFilter=$TestFilter"
}
$xharnessExit = Invoke-XHarness -Arguments $arguments

$verdict = Get-DeviceTestExitCode -Directory $Results -Platform 'Android'
# XHarness's code wins when the results don't explain the failure (it couldn't install or start the app, or it timed out).
if ($verdict -eq 94 -and $xharnessExit -ne 0) {
	$verdict = $xharnessExit
}
exit $verdict
