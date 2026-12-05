# DisplayBook.DeviceTests.Runners

dotnet/maui's device-test runner, as [CommunityToolkit.Maui](https://github.com/CommunityToolkit/Maui) vendors it,
copied from CommunityToolkit/Maui at commit `7b80992e4f32c64573afd10f20ea2cdd3755dcad` (main, 2026-11-16), which vendors
dotnet/maui at commit `2067dd42c6032fbc40d2e46245806679a85df5e6`. Both are MIT-licensed (`LICENSE-dotnet-maui.txt`,
`LICENSE-CommunityToolkit-Maui.txt`). dotnet/maui does not publish its runner as a NuGet package.

| Here | CommunityToolkit/Maui |
| --- | --- |
| `tests/DisplayBook.DeviceTests.Runners/` | `src/CommunityToolkit.Maui.DeviceTests.Runners/` |
| `tests/DisplayBook.DeviceTests.Runners.SourceGen/` | `src/CommunityToolkit.Maui.DeviceTests.Runners.SourceGen/` |

Every copied file starts with a `DisplayBook:` line naming its source, followed by the dotnet/maui header and
CommunityToolkit.Maui's own change notes (`Toolkit change:`). How DisplayBook runs the tests is in
[docs/testing.md](../../docs/testing.md#device-tests).

## What it does

- **Headless runner:** XHarness starts the app, the tests run with the XHarness xUnit runner, and the results are written
  as xUnit v2 XML.
  - Android: the `<ApplicationId>.TestInstrumentation` instrumentation writes `testResults.xml`.
  - iOS and Mac Catalyst: `xharness apple test` launches the app and collects `xunit-test-*.xml`.
  - Windows: `<App>.exe "<results.xml>" -1` writes the test categories to `devicetestcategories.txt`, and
    `<App>.exe "<results.xml>" <index>` runs one category and writes `<results>_<Category>.xml` and its log.
- **Visual runner:** the app started any other way. It lists the test assemblies and runs tests by hand.
- **Source generator:** generates the platform entry points from `ApplicationId`, `ApplicationTitle` and `RootNamespace`
  (Android `MainApplication`, `MainActivity`, `TestActivity` and `TestInstrumentation` with fixed Java names; iOS and
  Mac Catalyst `Program.Main` with the headless and visual app delegates). `SKIP_*` constants leave parts out.

## DisplayBook changes to the copied files

- **Names:** the assemblies and namespaces are `DisplayBook.DeviceTests.Runners(.SourceGen)` instead of
  `CommunityToolkit.Maui.DeviceTests.Runners(.SourceGen)`; the unpackaged-Windows switch is
  `_DisplayBookDeviceTestUnpackaged` and the coverage folder variable `DISPLAYBOOK_COVERAGE_DIRECTORY`.
- **Android test activity:** `HeadlessRunner/android/MauiTestActivity.cs` derives from `MauiAppCompatActivity` instead
  of `AppCompatActivity`, so the headless run has a .NET MAUI window. DisplayBook's page tests show the app's real
  `AppShell` in it: Shell routes and `Shell.Current` need a Shell in a window, and Android can't open a second one.
- **Analyzers:** `.editorconfig` marks every file as generated code, including the three that CommunityToolkit.Maui wrote
  itself and leaves to its analyzers (`TestRunLog.cs`, `TestApplicationDispatcher.cs`, `CoverageRecorder.cs`): here
  they are copied code like the rest.
- **Credits page:** `Assets/credits.html` has a doctype, `lang` and `<title>`, which SonarQube Cloud's HTML rules
  require.
- **Project files:** the `.csproj` files are DisplayBook's own (excluded from SonarQube Cloud analysis with
  `SonarQubeExclude`, and `CsWinRT1032` not reported, as for the test app).

## Updating it

Copy the two folders again from a newer CommunityToolkit/Maui commit, rename as above, and reapply the changes listed
here; then update the commit in this README. Keep `Microsoft.DotNet.XHarness.TestRunners.Xunit` (in the `.csproj`) on
the same version as the `xharness` tool in `dotnet-tools.json`, as CommunityToolkit.Maui does.
