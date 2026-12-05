# Testing

DisplayBook has three test suites, a coverage script that runs them all, and CI that runs that script and analyzes the results with SonarQube Cloud.

| Suite | What it tests | Runs on |
| --- | --- | --- |
| [`tests/DisplayBook.Tests`](#unit-tests) | Code that doesn't need MAUI: parsers, matchers, EPUB handling, sync logic, view model logic | `dotnet test`, anywhere |
| [`tests/DisplayBook.DeviceTests`](#device-tests) | Code that calls MAUI APIs, and the app's real pages in the real `AppShell` | Inside a MAUI app on Windows, Android, iOS or Mac Catalyst |
| [`tests/DisplayBook.ReaderTests`](#reader-tests) | The JavaScript reader engine (`EpubText.js`) | Headless Chromium, through Playwright |

```powershell
dotnet test .\tests\DisplayBook.Tests\DisplayBook.Tests.csproj
.\tools\device-tests\windows.ps1
cd .\tests\DisplayBook.ReaderTests; npm ci; npx playwright install chromium; npx playwright test
```

## Unit tests

`DisplayBook.Tests` is a plain xUnit project. It does **not** reference `DisplayBook.App`, because that would pull in MAUI. Instead its `.csproj` links individual source files:

```xml
<Compile Include="..\..\src\DisplayBook.App\Services\Opds\OpdsParserService.cs" Link="App\Services\Opds\OpdsParserService.cs" />
```

To test MAUI-free code from the app, add its file to that list, or the test project can't see it. Code that calls MAUI APIs (`FileSystem`, `SecureStorage`, `Preferences`, or anything reached through `BookStorageService`) belongs in the device tests instead. A class that is linked in but needs a few MAUI calls is split into two partial files, as `BookDetailsViewModel` is (see [Architecture](architecture.md#composition-and-navigation)).

Run one class or test with `--filter`:

```powershell
dotnet test .\tests\DisplayBook.Tests\DisplayBook.Tests.csproj --filter "FullyQualifiedName~OpdsParserServiceTests"
```

## Device tests

`DisplayBook.DeviceTests` runs xUnit inside a MAUI app on the device itself, so code that calls MAUI platform APIs is tested against the real platform implementations. It is built the way [CommunityToolkit.Maui's device tests](https://github.com/CommunityToolkit/Maui/tree/main/src/CommunityToolkit.Maui.DeviceTests) are: dotnet/maui's own device-test runner, copied into `tests/DisplayBook.DeviceTests.Runners` (see its README), started by [XHarness](https://github.com/dotnet/xharness) on Android, iOS and Mac Catalyst. dotnet/maui doesn't publish its runner as a package.

### Running them

One script per platform, in `tools/device-tests`. Each builds the app, runs the tests and prints a summary; the xUnit results and logs go to `artifacts/device-tests/<platform>`.

```powershell
.\tools\device-tests\windows.ps1
.\tools\device-tests\android.ps1                     # a booted emulator or one connected device
pwsh tools/device-tests/apple.ps1 -Platform ios           # on a Mac; an iPhone simulator on the active Xcode's iOS runtime (-Device <udid> for another)
pwsh tools/device-tests/apple.ps1 -Platform maccatalyst   # on a Mac
```

- **One category.** Every test class has a category (`[Category(TestCategory.X)]`). Run one with `-TestFilter 'Category=ReaderPage'`, or leave some out with `-TestFilter 'SkipCategories=ReaderPage,LibraryPage'`.
- **Windows runs each category in a process of its own.** The app is its own headless runner there: `DisplayBook.DeviceTests.exe <results.xml> -1` lists the categories and `DisplayBook.DeviceTests.exe <results.xml> <index>` runs one. A category whose app crashes is launched again, so a crash costs only that category. The library page tests used to crash this way, with an access violation in WinUI's `Microsoft.UI.Xaml.Controls.dll`: a use-after-free in WinUI's pull-to-refresh (`ScrollViewerIRefreshInfoProviderDefaultAnimationHandler`), whose 100 ms "refresh completed" animation could call back after the control was freed. LibraryPage no longer has a `RefreshView`; don't add one back. Its log, `results_<Category>.log` next to the results, names the last test that started (`[STRT]`).
- **Android, iOS and Mac Catalyst run through XHarness**, a local tool (`dotnet-tools.json`) from the public dotnet-eng feed, which `NuGet.config` maps it to. On Android it installs the APK and runs the generated `com.ahdf.displaybook.devicetests.TestInstrumentation`; the Debug APK is built with `EmbedAssembliesIntoApk=true`, since XHarness doesn't do Fast Deployment.
- **Exit codes** use XHarness's vocabulary on every platform: 0 passed, 1 test failures, 4 app not built, 70 timed out, 71 build failure, 80 app crash, 94 no results or no tests ran. The results file decides, not the runner's exit code: XHarness reports success for some crashes, and the Windows app ends itself with -1.
- **Mac Catalyst keychain.** Unsigned, the Mac Catalyst test app can't use the keychain (error -34018), so the three `FirebaseAuthServiceTests` that check a sign-in survives a restart are `[KeychainFact]`s, skipped there with that reason. To run them, copy `tests/DisplayBook.DeviceTests/Signing.local.props.example` to `Signing.local.props` (gitignored) and name a development identity and a macOS App Development profile that covers `com.ahdf.displaybook.devicetests` and the Mac (a free account works: let Xcode's automatic signing make the profile for a throwaway Mac Catalyst project with that bundle id and Keychain Sharing; a Personal Team profile expires after 7 days, so rebuild that project to renew it); the test app is then signed with a keychain access group (`Platforms/MacCatalyst/Entitlements.Signed.plist`) and runs them. CI builds it unsigned, so its Mac Catalyst job skips them. iOS Simulator doesn't need this.
- **The real Firebase project.** Every other test talks to `FakeFirebase` or stubbed HTTP; the `FirebaseLive` category (`FirebaseLiveTests`) talks to the real `displaybook-sync` project instead. It checks sign-up, sign-in, a refused password or duplicate account, a token refresh after a restart, a reading position pushed on one device being pulled on another and reaching one that's watching it live (over a stream that has to outlive the HTTP client's timeout), and that `database.rules.json` keeps each user's positions to that user. Each test signs up throwaway `displaybook-devicetest-…@example.com` accounts and deletes them, and the positions they wrote, when it ends; a failed delete fails the test. The tests need the Web API key: `MY_APP_SECRET` on Windows, and on Android, iOS and Mac Catalyst `FirebaseWebApiKeyEncoded` in `src/DisplayBook.App/Secrets.local.props`, which the test app's build bakes in as the app's does. Without it, as on CI, they're skipped. Leave them out of a run with `-TestFilter 'SkipCategories=FirebaseLive'`.
- **Not `dotnet test`.** The project is not a test project (`IsTestProject` is false), so `dotnet test` on the solution leaves it out.
- **Debugging.** Started from the IDE or by hand, the app shows the visual runner instead, where tests can be run and inspected one at a time. On Android, the page tests take over the runner's only window, so restart the app to run more by hand afterwards.

### How the test app is built

- **The runner writes the entry points.** Its source generator (`tests/DisplayBook.DeviceTests.Runners.SourceGen`) generates `MainApplication`, the headless `TestActivity` and `TestInstrumentation` on Android, and `Program.Main` with the visual and headless app delegates on iOS and Mac Catalyst. On Android, DisplayBook.App's own `MainActivity` stays the launcher (`SKIP_VISUAL_RUNNER_ACTIVITY_GENERATION`), because the reader and the book picker cast the current activity to it. iOS and Mac Catalyst use the runner's `MauiTestSceneDelegate` (UIKit scene life cycle).
- **All of DisplayBook.App is compiled in.** The app is an executable, so it can't be referenced; the test project includes its `.cs` and `.xaml` files instead, with each platform's files added for that platform.
- **The app's own registrations.** The test app's `MauiProgram` calls `AddDisplayBook()`, so pages, view models and services come from the same registrations and Shell routes the app uses. It then replaces everything that reaches beyond the device:
  - Every named `HttpClient` goes to an in-memory `FakeServer` (`FakeNetwork.Opds`, `.Firebase`, `.GoogleBooks`, `.OpenLibrary`, `.Default`). `FakeCalibre` and `FakeFirebase` set up realistic servers on them.
  - The file and folder pickers are `FakeBookPicker`, and mDNS discovery is `FakeBonjourDiscovery`.
  - Alerts, action sheets and prompts are answered by `TestDialogs`, through the keyed services MAUI 10 checks before showing a dialog. Queue an answer with `TestDialogs.AnswerNextAlert(true)`; with none queued, an alert is declined.
- **Pages run in the real app shell.** `TestApp.GetShellAsync()` shows DisplayBook.App's `AppShell` in a .NET MAUI window that stays for the whole run. View models' `Shell.Current` calls reach it, because it is the only window holding a Shell. Where the window comes from depends on the platform (`Support/TestApp.*.cs`):
  - **Windows:** the headless runner runs inside the visual runner's MAUI app, and the shell takes over its window. With a second window, `Shell.Current` would pick whichever window is activated, and throw whenever another app on the desktop had the focus. Started by hand, the visual runner keeps its window and the shell gets a second one.
  - **Android:** the test activity's own window, which can't have a second. The runner's `MauiTestActivity` is a `MauiAppCompatActivity` for this (the one DisplayBook change to the copied runner).
  - **iOS and Mac Catalyst:** a `UIWindow` of its own in the runner's scene, attached to a new MAUI `Window`, as CommunityToolkit.Maui's `MauiWindowHostTestBase` hosts pages: the headless runner's window is not a MAUI window.

  Navigate with `TestApp.GoToAsync<TPage>(route)` and reset with `TestApp.ResetNavigationAsync()`. The app's colours and named styles are loaded into the shell's application's resources; its implicit styles are not, because they break the runner's own UI.

### Writing device tests

- **Start from a clean sandbox.** Derive from `AppDataTest`. Each test then starts from `AppDataSandbox.ResetAsync()`: no library, database rows, OPDS servers, downloads, stored sign-in or fake state. The app's DI singletons hold state of their own, so the reset clears them through their APIs. Because the tests share process-wide state, they don't run in parallel.
- **Keep the test app's id distinct.** `AppDataSandbox` refuses to run unless the process is the test app (`ApplicationId` `com.ahdf.displaybook.devicetests`). Keep that id different from DisplayBook.App's; it is what keeps these tests away from a real library.
- **A category for every class.** Put `[Category(TestCategory.X)]` on each test class, with a constant from `Support/TestCategory.cs` (add one for a new class). `InfrastructureTests` fails if a class has none, two, or a string that isn't a constant: on Windows a test outside a category would never run.
- **UI tests.** Tests that touch pages or the UI thread use `[UIFact]` (`Support/UIFactAttribute.cs`), which runs the test case on the UI thread, constructor and cleanup included. Wait for asynchronous UI with `Wait.UntilAsync`, which keeps the dispatcher running; give it a `Func<string>` description to report the state it saw when it times out.
- **Don't assume one platform's timing.** The same test runs on Windows, Android, iOS and Mac Catalyst. For example, the reader reports its theme again whenever it restyles, which on Android happens after a book opens, when the safe-area insets settle; the bridge test sends a theme name the reader never uses, rather than counting every report.
- **Waits are assertions.** `Wait.UntilAsync` fails the test when its condition never holds, so it is an assertion. It is marked `[AssertionMethod]` (`Support/AssertionMethodAttribute.cs`) so SonarQube Cloud counts it as one, including through `TestApp.WaitForPageAsync`. Don't add assertions that repeat what a wait already checked; assert only what the test hasn't proved yet.
- **Test books.** `TestEpub.Write` makes small valid EPUBs; different titles give different content hashes.
- **No network.** No test should need the network; set up routes on `FakeNetwork` instead.
- **Disposable classes.** A class that implements `IDisposable` must be `partial` on Windows (CsWinRT1028 is an error in this repository).
- **Crash log.** An unhandled exception that ends the app is written to `%TEMP%\DisplayBook.DeviceTests.crash.log`.

## Reader tests

`DisplayBook.ReaderTests` tests `src/DisplayBook.Viewer/Resources/Raw/DisplayBookViewer/EpubText.js` in headless Chromium, the engine behind the Windows reader's WebView2 and Android's WebView. It writes JavaScript coverage as LCOV for SonarQube Cloud. It needs Node.js.

```powershell
cd tests\DisplayBook.ReaderTests
npm ci
npx playwright install chromium
npx playwright test
```

- **How the reader is hosted.** `tests/support/reader.js` loads the real `index.html` and `EpubText.js` from the repository. It answers every request to `https://displaybook.invalid` itself, the host name the app uses on Windows: the reader files, a generated four-chapter combined document (the shape `CombinedDocumentBuilder` produces), and its cover image.
- **How bridge messages are captured.** The reader sends messages to the app by navigating to its bridge URL, which it takes from the `bridge` query parameter. The tests point it at `https://displaybook.invalid/bridge`, so each message becomes a request that the route records (in `reader.messages`) and then aborts, as `EpubReaderView` cancels it.
- **Same-task messages coalesce.** Two messages sent in the same task merge, because the second navigation replaces the first, in the app as here. Assert on the page's state, or on messages that are sent on their own.
- **Assertions Sonar recognizes.** SonarQube Cloud recognizes `expect(…)` as an assertion but not `expect.poll(…)`. A test that only waits needs a plain `expect` on something the wait didn't already prove.

## Coverage

```powershell
.\tools\coverage.ps1                    # -SkipDeviceTests / -SkipReaderTests to leave a suite out
```

It runs the unit tests and the Windows device tests under `dotnet-coverage` (a local tool in `dotnet-tools.json`), and the reader tests under Chromium's JavaScript coverage. It writes, under `artifacts/coverage/`:

| File | Contents |
| --- | --- |
| `coverage.xml` | Merged .NET coverage (Visual Studio XML), read by SonarQube Cloud |
| `unit.xml`, `device-windows-*.xml` | The per-suite reports it merges |
| `reader-js/lcov.info` | `EpubText.js` coverage, read by SonarQube Cloud |

The device tests run through `tools/device-tests/windows.ps1`, one category per app process, each under `dotnet-coverage`. A category whose app crashes is launched again, up to three times (coverage from every attempt is merged), and if it crashes every time, it is run once without coverage to prove its tests pass, with a warning. A failing test fails the run.

## Continuous integration

`.github/workflows/build.yml` runs on every push to `main` and every pull request, on Windows:

1. Installs Java (for the scanner), the .NET SDK from `global.json`, Node.js (for the reader tests) and the MAUI workload, and decodes the Android keystore when its secret is present.
2. Starts the SonarQube Cloud scanner.
3. Builds `DisplayBook.slnx`.
4. Runs `tools/coverage.ps1`.
5. Ends the scanner, which uploads the analysis.

Pull requests from Dependabot and from forks get no repository secrets. Without `SONAR_TOKEN` the workflow skips steps 2 and 5 (with a warning on the run) and still builds and tests. To analyze Dependabot PRs too, add `SONAR_TOKEN` as a Dependabot secret as well (Settings > Secrets and variables > Dependabot).

Platform-only code that no test here can run (Android, iOS and Mac files and folders, the app's platform entry points), the tests themselves, and `tools/` are excluded from coverage. Results are on [SonarQube Cloud](https://sonarcloud.io/project/overview?id=ne0rrmatrix_EbpubReaderV2).

The device tests on Android, iOS and Mac Catalyst don't run on CI: run them locally before pushing, Android on Windows (a booted emulator or a connected device) and iOS and Mac Catalyst on a Mac, with the scripts under [Device tests](#device-tests). `.github/workflows/device-tests.yml` can still run them on GitHub's runners by hand, from the Actions tab (Device Tests > Run workflow), with the same scripts:

| Job | Runner | What it does |
| --- | --- | --- |
| Android API 36 | `ubuntu-24.04` | Enables KVM, builds the APK, boots an x86_64 emulator (`reactivecircus/android-emulator-runner`) and runs `android.ps1` |
| iOS Simulator, Mac Catalyst | `xcode-27` (GitHub's macOS image with Xcode 27) | Selects Xcode 27.2, the version the .NET 11 iOS and Mac Catalyst workloads build with, and runs `apple.ps1` |

Each job uploads `artifacts/device-tests/` (the xUnit results, XHarness's logs and logcat). The run takes an optional TestFilter.

## Checking for SonarQube Cloud issues before pushing

SonarQube Cloud reports issues from Sonar's own rules and from every compiler diagnostic in the build, including suggestion-level ones that never show in the build output. Check before pushing, so a pull request doesn't need another round of CI.

**C# and PowerShell:** run the precheck script.

```powershell
.\tools\sonar-precheck.ps1          # issues on the lines you changed since origin/main
.\tools\sonar-precheck.ps1 -All     # every issue in the solution
.\tools\sonar-precheck.ps1 -Offline # don't call SonarQube Cloud
```

The script builds the solution with `SonarPrecheck=true`. That build mode (in `Directory.Build.props` and `Directory.Build.targets`):

- builds into separate `bin/sonar` and `obj/sonar` folders, so it never touches the normal build or a running app;
- adds the `SonarAnalyzer.CSharp` analyzer, with the project's quality profile read from SonarQube Cloud's public API;
- writes each compilation's SARIF log, the file the scanner imports compiler diagnostics from.

The script then reports what the pull request analysis would:

- only issues on lines changed since the branch left `origin/main`;
- not issues SonarQube Cloud already has on `main`, whether open or marked accepted or false positive;
- in test projects, only test-specific Sonar rules (such as "add at least one assertion") plus compiler diagnostics, as the scanner does.

The first run takes about a minute and a half; later runs are incremental. Normal and CI builds never use this mode.

**JavaScript, CSS and HTML:** in VS Code, install [SonarQube for IDE](https://marketplace.visualstudio.com/items?itemName=SonarSource.sonarlint-vscode) and bind it to the SonarQube Cloud project (connected mode, organization `ne0rrmatrix`, project `ne0rrmatrix_EbpubReaderV2`), so it uses the same rules. Before committing, run **SonarQube: Analyze Changed Files with SonarQube** from the Command Palette. Its automatic analysis only covers files open in the editor, so changes made outside the editor are missed without this.

**PowerShell:** the precheck script checks changed `.ps1` files too, with [PSScriptAnalyzer](https://github.com/PowerShell/PSScriptAnalyzer) standing in for SonarQube Cloud's PowerShell rules, which have no local analyzer. Install it once with `Install-Module PSScriptAnalyzer -Scope CurrentUser`; without it, the script warns and skips PowerShell. Each SonarQube Cloud rule is mapped to its PSScriptAnalyzer equivalent and reported under the Sonar key (for example `S8626 … (PSAvoidAssignmentToAutomaticVariable)`). `Write-Host` is reported only inside functions not named `Show-…`, as SonarQube Cloud's S8677 does. A few rules have no equivalent and are only checked on CI: S3776 (cognitive complexity), S1135 (TODO comments), and S8621 (indentation of multi-line pipelines; PSScriptAnalyzer's indentation rule checks all indentation, so it would report what SonarQube Cloud doesn't). SonarQube for IDE has no PowerShell analyzer. A function that writes to the console by design can say so with `[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = '…')]` on its `param` block, as `Invoke-Checked` in `tools/coverage.ps1` does.
