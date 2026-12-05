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

	Exit codes: 0 passed, 1 test failures, 3 not a Mac or the active Xcode doesn't match the workload, 4 app not built,
	71 build failure, 94 no results or no tests ran, and XHarness's own codes (7x, 8x) when it fails to start the app.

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

	# iOS only: the UDID of the simulator to use. Without it, an available iPhone simulator on the iOS runtime that matches
	# the active Xcode's simulator SDK (else the newest): XHarness's own default device type, iPhone 11 Pro, isn't
	# supported by every runtime.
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

# The active Xcode (the one xcode-select points to, or DEVELOPER_DIR) must be the one the installed iOS/Mac Catalyst
# workload was built against, or the build fails in confusing ways. The workload's SDK pack names that version,
# e.g. Microsoft.iOS.Sdk.net11.0_27.2.
$xcodeVersion = if ((xcodebuild -version 2>$null | Select-Object -First 1) -match '^Xcode (\d+)\.(\d+)') { "$($Matches[1]).$($Matches[2])" }
# The .NET install that will build: the one holding the SDK `dotnet` on PATH resolves (global.json included), as
# `dotnet --list-sdks` shows it, e.g. "11.0.100 [/Users/me/Library/Application Support/dotnetup/dotnet/sdk]".
# Not DOTNET_ROOT: the muxer finds SDKs from its own location, and some pwsh launchers set DOTNET_ROOT to another install.
$dotnetSdkVersion = dotnet --version 2>$null
$sdkLine = dotnet --list-sdks 2>$null | Where-Object { $_ -like "$dotnetSdkVersion *" } | Select-Object -First 1
$dotnetRoot = if ($sdkLine -match '\[(.+)\]$') { Split-Path $Matches[1] }
$packPrefix = if ($Platform -eq 'ios') { 'Microsoft.iOS.Sdk' } else { 'Microsoft.MacCatalyst.Sdk' }
$packVersions = @($dotnetRoot | Where-Object { $_ } | ForEach-Object { Get-ChildItem -LiteralPath (Join-Path $_ 'packs') -Directory -Filter "$packPrefix.$(Get-NetVersion)_*" -ErrorAction SilentlyContinue } |
	ForEach-Object { $_.Name.Substring($_.Name.LastIndexOf('_') + 1) })
if ($packVersions.Count -eq 0) {
	Write-Warning "Couldn't find the $packPrefix.$(Get-NetVersion)_* workload pack under $(if ($dotnetRoot) { Join-Path $dotnetRoot 'packs' } else { "the .NET install of SDK $dotnetSdkVersion" }); skipping the Xcode version check."
} elseif ($xcodeVersion -and $packVersions -notcontains $xcodeVersion) {
	Write-Error ("The active Xcode is $xcodeVersion, but the $Platform workload needs Xcode $($packVersions -join ' or '). " +
		"Run 'sudo xcode-select -s <path to that Xcode>.app/Contents/Developer' (or set DEVELOPER_DIR for one run).") -ErrorAction Continue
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

# The UDID of an available iPhone simulator, $null if there is none. Its runtime is the one matching the active Xcode's
# simulator SDK, else the newest; device-specific runtimes (com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4) are
# left out. Ties go to a booted simulator, then by name, so the choice doesn't depend on simctl's ordering.
function Find-IosSimulator {
	[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console progress output.')]
	[OutputType([string])]
	param()

	$sdkVersion = xcrun --sdk iphonesimulator --show-sdk-version 2>$null
	$list = xcrun simctl list devices available --json | ConvertFrom-Json
	$candidates = foreach ($runtime in $list.devices.PSObject.Properties) {
		if ($runtime.Name -notmatch '^com\.apple\.CoreSimulator\.SimRuntime\.iOS-(\d+)-(\d+)$') {
			continue
		}
		$version = [version]"$($Matches[1]).$($Matches[2])"
		foreach ($simulator in $runtime.Value) {
			if ($simulator.name -like 'iPhone*') {
				[pscustomobject]@{ MatchesSdk = "$version" -eq $sdkVersion; Version = $version; Booted = $simulator.state -eq 'Booted'; Name = $simulator.name; Udid = $simulator.udid }
			}
		}
	}
	$chosen = $candidates |
		Sort-Object -Property @{ Expression = 'MatchesSdk'; Descending = $true }, @{ Expression = 'Version'; Descending = $true }, @{ Expression = 'Booted'; Descending = $true }, 'Name' |
		Select-Object -First 1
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
