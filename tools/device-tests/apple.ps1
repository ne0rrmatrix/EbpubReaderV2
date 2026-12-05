<#
.SYNOPSIS
	Builds the device-test app for iOS (simulator) or Mac Catalyst and runs its tests with XHarness. Needs a Mac.

.DESCRIPTION
	As CommunityToolkit.Maui's eng/devices/ios.ps1 and catalyst.ps1 (and dotnet/maui's ios.cake and catalyst.cake):
	  iOS:          dotnet build -f <tfm>-ios -p:RuntimeIdentifier=iossimulator-<arch> -p:CodesignRequireProvisioningProfile=false
	                xharness apple test --target ios-simulator-64 --device <udid>
	  Mac Catalyst: dotnet build -f <tfm>-maccatalyst -p:RuntimeIdentifier=maccatalyst-<arch>
	                xharness apple test --target maccatalyst
	The runner's source generator picks the headless runner when XHarness starts the app, and the filter reaches it as
	the TestFilter environment variable. XHarness reports success for some crashes, so the results decide the exit
	code (see device-tests-shared.ps1).

	Exit codes: 0 passed, 1 test failures, 4 app not built, 71 build failure, 94 no results or no tests ran, and
	XHarness's own codes (7x, 8x) when it fails to start the app.

.EXAMPLE
	pwsh tools/device-tests/apple.ps1 -Platform ios

.EXAMPLE
	pwsh tools/device-tests/apple.ps1 -Platform maccatalyst -TestFilter 'Category=ReaderPage'
#>
[CmdletBinding()]
param(
	[Parameter(Mandatory = $true)]
	[ValidateSet('ios', 'maccatalyst')]
	[string] $Platform,

	[string] $Configuration = 'Debug',

	# Defaults to artifacts/device-tests/<platform>.
	[string] $Results,

	# 'Category=<name>' or 'SkipCategories=<name>[,<name>]', passed to the runner. Empty runs every test.
	[string] $TestFilter = $env:TEST_FILTER,

	[switch] $NoBuild,

	# iOS only: the UDID of the simulator to use. Without it, an available iPhone simulator on the newest iOS runtime
	# (a booted one if there is one): XHarness's own default device type, iPhone 11 Pro, isn't supported by every runtime.
	[string] $Device,

	[string] $Timeout = '00:45:00',
	[string] $LaunchTimeout = '00:10:00'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'device-tests-shared.ps1')

if (-not $IsMacOS) {
	Write-Error 'iOS and Mac Catalyst device tests need a Mac.' -ErrorAction Continue
	exit 3
}

$architecture = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [Runtime.InteropServices.Architecture]::Arm64) { 'arm64' } else { 'x64' }
$framework = "$(Get-NetVersion)-$Platform"
if ($Platform -eq 'ios') {
	$runtimeIdentifier = "iossimulator-$architecture"
	$properties = @("RuntimeIdentifier=$runtimeIdentifier", 'CodesignRequireProvisioningProfile=false')
	$target = 'ios-simulator-64'
} else {
	$runtimeIdentifier = "maccatalyst-$architecture"
	$properties = @("RuntimeIdentifier=$runtimeIdentifier")
	$target = 'maccatalyst'
}
if (-not $Results) {
	$Results = Join-Path $script:RepoRoot "artifacts/device-tests/$Platform"
}

if (-not $NoBuild -and -not (Invoke-DeviceTestBuild -Framework $framework -Configuration $Configuration -Property $properties)) {
	exit 71
}

$binDirectory = Join-Path (Split-Path $script:DeviceTestProject) "bin/$Configuration/$framework/$runtimeIdentifier"
$app = Get-ChildItem -LiteralPath $binDirectory -Directory -Filter '*.app' -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $app) {
	Write-Error "No .app bundle under $binDirectory. Build it first (leave out -NoBuild)." -ErrorAction Continue
	exit 4
}

# The UDID of an available iPhone simulator on the newest iOS runtime, preferring a booted one; $null if there is none.
function Find-IosSimulator {
	[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console progress output.')]
	[OutputType([string])]
	param()

	$list = xcrun simctl list devices available --json | ConvertFrom-Json
	$candidates = foreach ($runtime in $list.devices.PSObject.Properties) {
		if ($runtime.Name -notmatch 'SimRuntime\.iOS-(\d+)-(\d+)') {
			continue
		}
		$version = [version]"$($Matches[1]).$($Matches[2])"
		foreach ($simulator in $runtime.Value) {
			if ($simulator.name -like 'iPhone*') {
				[pscustomobject]@{ Version = $version; Booted = $simulator.state -eq 'Booted'; Name = $simulator.name; Udid = $simulator.udid }
			}
		}
	}
	$chosen = $candidates | Sort-Object -Property @{ Expression = 'Version'; Descending = $true }, @{ Expression = 'Booted'; Descending = $true } | Select-Object -First 1
	if ($chosen) {
		Write-Host "Simulator: $($chosen.Name), iOS $($chosen.Version) ($($chosen.Udid))"
		return $chosen.Udid
	}
	return $null
}

if ($Platform -eq 'ios' -and -not $Device) {
	$Device = Find-IosSimulator
}

Initialize-DeviceTestResultsDirectory -Path $Results
Write-DeviceTestHeader "Testing $($app.Name) on $target"
$arguments = @('apple', 'test', "--app=$($app.FullName)", "--target=$target")
if ($Device) {
	$arguments += "--device=$Device"
}
$arguments += @("--output-directory=$Results", "--timeout=$Timeout", "--launch-timeout=$LaunchTimeout", '--verbosity=Debug')
if ($TestFilter) {
	$arguments += "--set-env=TestFilter=$TestFilter"
}
$xharnessExit = Invoke-XHarness -Arguments $arguments

$label = if ($Platform -eq 'ios') { 'iOS' } else { 'Mac Catalyst' }
$verdict = Get-DeviceTestExitCode -Directory $Results -Platform $label
if ($verdict -eq 94 -and $xharnessExit -ne 0) {
	$verdict = $xharnessExit
}
exit $verdict
