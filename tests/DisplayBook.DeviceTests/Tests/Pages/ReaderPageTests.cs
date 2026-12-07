using System.Diagnostics;
using System.Net;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;
using DisplayBook.App.Services;
using DisplayBook.App.ViewModels;
using DisplayBook.App.Views;
using DisplayBook.DeviceTests.Support;
using DisplayBook.Viewer.Bridge;
using DisplayBook.Viewer.Controls;
using DisplayBook.Viewer.Models;

namespace DisplayBook.DeviceTests.Tests.Pages;

/// <summary>
/// The reader end to end: the real ReaderPage in the app shell, its EpubReaderView hosting the
/// real WebView and JavaScript reader, and the bridge between them. Bridge messages are sent from
/// JavaScript exactly the way the reader sends them, posted to the WebView's message channel.
/// Synced reading positions come from the fake Realtime Database (FakeRealtimeDatabase).
/// </summary>
[Category(TestCategory.ReaderPage)]
public class ReaderPageTests : AppDataTest
{
	static readonly TimeSpan readerTimeout = TimeSpan.FromSeconds(60);

	sealed record OpenReader(ReaderPage Page, EpubReaderView Reader, ReaderViewModel ViewModel, BookSummary Book);

	static async Task<BookSummary> ImportBookAsync(string title = "Reader Test Book")
	{
		IReadOnlyList<BookSummary> imported = await TestApp.GetService<IBookImportService>().ImportLocalFileAsync(TestEpub.Write(title, chapters: 4));
		return Assert.Single(imported);
	}

	static async Task<OpenReader> OpenAsync(BookSummary book)
	{
		await TestApp.GetShellAsync();
		await TestApp.ResetNavigationAsync();
		ReaderPage page = await TestApp.GoToAsync<ReaderPage>($"reader?id={book.Id}");
		return await WaitForReaderAsync(page, book);
	}

	static async Task<OpenReader> WaitForReaderAsync(ReaderPage page, BookSummary book)
	{
		EpubReaderView reader = page.FindByName<EpubReaderView>("Reader");
		ReaderViewModel viewModel = (ReaderViewModel)page.BindingContext;
		View overlay = reader.FindByName<View>("LoadingOverlay");
		string? error = null;
		reader.ReaderError += (_, message) => error ??= message;
		await Wait.UntilAsync(
			() => error is not null || (viewModel.Book?.Id == book.Id && !overlay.IsVisible),
			"the reader to open the book",
			readerTimeout);
		Assert.True(error is null, $"The reader reported an error: {error}");
		await Wait.UntilAsync(() => !string.IsNullOrEmpty(viewModel.Locator.ResourceHref), "the reader to report its position", readerTimeout);
		await WaitForQuietBridgeAsync(reader);
		return new OpenReader(page, reader, viewModel, book);
	}

	/// <summary>
	/// Waits until the reader has sent no bridge message for a moment. Just after a book opens, EpubText.js can still
	/// send a few (such as a repeated locationChanged), and a test's own bridge navigation sent then can be replaced by
	/// one of them and lost.
	/// </summary>
	static async Task WaitForQuietBridgeAsync(EpubReaderView reader)
	{
		TimeSpan quietFor = TimeSpan.FromMilliseconds(500);
		Stopwatch sinceLastMessage = Stopwatch.StartNew();
		void OnMessageReceived(object? sender, ReaderMessageEventArgs e) => sinceLastMessage.Restart();
		reader.MessageReceived += OnMessageReceived;
		try
		{
			await Wait.UntilAsync(() => sinceLastMessage.Elapsed >= quietFor, "the reader's bridge messages to settle", readerTimeout);
		}
		finally
		{
			reader.MessageReceived -= OnMessageReceived;
		}
	}

	/// <summary>
	/// Sends a bridge message as EpubText.js's notifyNative does, and waits for the reader to receive it.
	/// </summary>
	static async Task SendBridgeMessageAsync(EpubReaderView reader, string type, string payloadJson = "{}")
	{
		bool received = false;
		void OnMessageReceived(object? sender, ReaderMessageEventArgs e) => received |= e.Message.Type == type;
		reader.MessageReceived += OnMessageReceived;
		try
		{
			await PostBridgeMessagesAsync(reader, BridgeMessage(type, payloadJson));
			await Wait.UntilAsync(() => received, $"the reader to receive the {type} bridge message");
		}
		finally
		{
			reader.MessageReceived -= OnMessageReceived;
		}
	}

	/// <summary>A JS expression for a bridge message's JSON, as notifyNative builds it.</summary>
	static string BridgeMessage(string type, string payloadJson = "{}") =>
		$"JSON.stringify({{ type: '{type}', payload: {payloadJson} }})";

	/// <summary>
	/// Posts messages, all in one go, to the WebView's message channel, which EpubText.js finds the same way. Fails if
	/// the platform didn't give the reader a channel.
	/// </summary>
	static async Task PostBridgeMessagesAsync(EpubReaderView reader, params string[] messageExpressions)
	{
		string posts = string.Concat(messageExpressions.Select(message => $"channel.postMessage({message}); "));
		string? result = await reader.FindByName<WebView>("ReaderWebView").EvaluateJavaScriptAsync(
			"(() => { const channel = window.chrome?.webview ?? window.webkit?.messageHandlers?.displayBook ?? window.displayBookBridge; " +
			$"if (!channel) {{ return 'missing'; }} {posts}return 'posted'; }})()");

		// Platforms disagree about whether a string result comes back quoted.
		Assert.Contains("posted", result ?? string.Empty, StringComparison.Ordinal);
	}

	/// <summary>
	/// Presses keys in the reader, as the user does, so the moves they make are the user's: positions the app sets
	/// (<see cref="EpubReaderView.SetLocatorAsync"/>) aren't synced.
	/// </summary>
	static async Task PressKeysAsync(EpubReaderView reader, params string[] keys) =>
		await reader.FindByName<WebView>("ReaderWebView").EvaluateJavaScriptAsync(
			string.Concat(keys.Select(key => $"document.dispatchEvent(new KeyboardEvent('keydown', {{ key: '{key}', bubbles: true }})); ")) + "'pressed'");

	/// <summary>Moves to the next chapter as the user does: to the chapter's last page, then one page on.</summary>
	static async Task ReadOnToNextChapterAsync(OpenReader open, int index)
	{
		await PressKeysAsync(open.Reader, "End", "ArrowRight");
		await Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(index), $"the reader to move to chapter {index}", readerTimeout);
	}

	static async Task<BookSummary?> SavedBookAsync(string bookId) =>
		await TestApp.GetService<IBookCatalogService>().GetBookAsync(bookId);

	static string Chapter(int index) => $"OEBPS/Text/ch{index}.xhtml";

	/// <summary>
	/// Waits for a book opened at a saved position to reach it. The reader lays out the first
	/// chapter before moving there, and when that first chapter's position report arrives after
	/// readerReady (on a slow machine), EpubReaderView takes it as the answer to the start locator:
	/// the loading overlay clears on chapter 1 and the requested chapter follows a moment later.
	/// </summary>
	static Task WaitForChapterAsync(OpenReader open, int index) =>
		Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(index), $"the reader to reach chapter {index}", readerTimeout);

	/// <summary>
	/// The app losing and regaining focus. ReaderPage listens on its own window, or on the app's
	/// first window when its own isn't set yet as it appears; the app has only one window, but
	/// under test the first is the runner's, and raising focus events on the runner's window
	/// breaks the runner. So the page's two focus handlers are called directly instead.
	/// </summary>
	static void LoseFocus(ReaderPage page) => InvokeFocusHandler(page, "OnWindowDeactivated");

	static void RegainFocus(ReaderPage page) => InvokeFocusHandler(page, "OnWindowActivated");

	static void InvokeFocusHandler(ReaderPage page, string handler) =>
		typeof(ReaderPage)
			.GetMethod(handler, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
			.Invoke(page, [null, EventArgs.Empty]);

	[UIFact]
	public async Task OpenFromDetails_ShowsTheBookAndSavesTheReadingPosition()
	{
		BookSummary book = await ImportBookAsync();
		await TestApp.GetShellAsync();
		await TestApp.ResetNavigationAsync();

		BookDetailsPage details = await TestApp.GoToAsync<BookDetailsPage>($"Details?id={book.Id}");
		BookDetailsViewModel detailsViewModel = (BookDetailsViewModel)details.BindingContext;
		await Wait.UntilAsync(() => detailsViewModel.Book is not null, "the details page to load the book");
		await detailsViewModel.OpenCommand.ExecuteAsync(null);
		OpenReader open = await WaitForReaderAsync(await TestApp.WaitForPageAsync<ReaderPage>(), book);

		Assert.Equal(Chapter(1), open.ViewModel.Locator.ResourceHref);
		await Wait.UntilAsync(() => SavedBookAsync(book.Id).Result?.LocatorResourceHref == Chapter(1), "the position to be saved");
		Assert.NotNull((await SavedBookAsync(book.Id))!.LastOpenedAt);
	}

	[UIFact]
	public async Task SetLocator_MovesToAnotherChapterAndSavesIt()
	{
		OpenReader open = await OpenAsync(await ImportBookAsync());

		await open.Reader.SetLocatorAsync(new EpubLocator(Chapter(3), 0, 1));

		await Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(3), "the reader to move to chapter 3", readerTimeout);
		await Wait.UntilAsync(() => SavedBookAsync(open.Book.Id).Result?.LocatorResourceHref == Chapter(3), "chapter 3 to be saved");
	}

	[UIFact]
	public async Task Reopening_ResumesAtTheSavedPosition()
	{
		BookSummary book = await ImportBookAsync();
		await TestApp.GetService<IBookCatalogService>().SaveLocatorAsync(book.Id, Chapter(2), 0, 1);

		OpenReader open = await OpenAsync(book);

		await WaitForChapterAsync(open, 2);
	}

	[UIFact]
	public async Task OpeningASecondBook_ReusesTheLoadedReader()
	{
		await OpenAsync(await ImportBookAsync("First Book"));

		OpenReader second = await OpenAsync(await ImportBookAsync("Second Book"));

		Assert.Equal("Second Book", second.ViewModel.Book!.Title);
		Assert.Equal(Chapter(1), second.ViewModel.Locator.ResourceHref);
	}

	[UIFact]
	public async Task OpeningABook_WhenTheReaderDoesNotAnswer_ReloadsTheReaderAndOpensIt()
	{
		OpenReader first = await OpenAsync(await ImportBookAsync("First Book"));
		BookSummary secondBook = await ImportBookAsync("Second Book");
		int shellLoads = 0;
		first.Reader.MessageReceived += (_, e) => shellLoads += e.Message.Type == "shellReady" ? 1 : 0;

		// Stands in for a WebView that never answers, as Android's does once it has destroyed it: handing the next book
		// to this shell blocks for longer than EpubReaderView waits, so it must give up, reload the shell and try again.
		await first.Reader.FindByName<WebView>("ReaderWebView").EvaluateJavaScriptAsync(
			"window.DisplayBookReader.loadPublication = () => { const end = Date.now() + 8000; while (Date.now() < end) { } }; 'stalled'");
		first.Page.ApplyQueryAttributes(new Dictionary<string, object> { ["id"] = secondBook.Id });

		OpenReader second = await WaitForReaderAsync(first.Page, secondBook);
		Assert.Equal("Second Book", second.ViewModel.Book!.Title);
		Assert.Equal(1, shellLoads);
	}

	[UIFact]
	public async Task BridgeMessages_RaiseTheMatchingEvents()
	{
		OpenReader open = await OpenAsync(await ImportBookAsync());
		// The reader also reports its own theme whenever it restyles (on Android when the safe-area
		// insets settle after the book opens), so the test sends a theme name the reader never uses.
		const string sentTheme = "device-test-theme";
		List<string> themes = [];
		List<bool> chrome = [];
		List<string> errors = [];
		int settingsRequests = 0;
		open.Reader.ThemeChanged += (_, theme) => themes.Add(theme);
		open.Reader.ChromeVisibilityChanged += (_, visible) => chrome.Add(visible);
		open.Reader.ReaderError += (_, error) => errors.Add(error);
		open.Reader.SettingsRequested += (_, _) => settingsRequests++;

		// Back to back, as the reader sends them: every one must arrive, in order, including the one after the two
		// the reader rejects.
		await PostBridgeMessagesAsync(
			open.Reader,
			BridgeMessage("themeChanged", "{ theme: '" + sentTheme + "' }"),
			BridgeMessage("themeChanged", "{ theme: '' }"),
			BridgeMessage("chromeVisibilityChanged", "{ visible: true }"),
			BridgeMessage("chromeVisibilityChanged", "{ visible: 'yes' }"),
			BridgeMessage("requestSettings"),
			BridgeMessage("readerError", "{ message: 'Chapter failed to render.' }"),
			BridgeMessage("readerError", "{ message: '' }"),
			BridgeMessage("openExternalLink", "{ url: 'ftp://example.invalid/book' }"),
			BridgeMessage("somethingNew"),
			"'{ not json'",
			"''",
			BridgeMessage("chromeVisibilityChanged", "{ visible: false }"));
		await Wait.UntilAsync(
			() => errors.Count == 4 && themes.Contains(sentTheme) && chrome.Count == 2 && settingsRequests == 1,
			() => $"every bridge message to be handled (errors: [{string.Join(" | ", errors)}], themes: [{string.Join(", ", themes)}], chrome: {chrome.Count}, settings requests: {settingsRequests})");

		Assert.Single(themes, theme => theme == sentTheme);
		Assert.DoesNotContain(string.Empty, themes);
		Assert.Equal([true, false], chrome);
		Assert.Equal("Chapter failed to render.", errors[0]);
		Assert.Equal("The reader could not open the publication.", errors[1]);
		Assert.StartsWith("The reader bridge sent invalid JSON", errors[2]);
		Assert.Equal("The reader bridge sent an empty message.", errors[3]);
	}

	// A listener that throws while a message is handled is reported as a reader error, and the channel carries on with
	// the messages after it.
	[UIFact]
	public async Task BridgeMessage_WhoseHandlingFails_IsReportedAndTheNextStillArrives()
	{
		OpenReader open = await OpenAsync(await ImportBookAsync());
		List<string> errors = [];
		List<bool> chrome = [];
		open.Reader.ReaderError += (_, error) => errors.Add(error);
		open.Reader.ChromeVisibilityChanged += (_, visible) => chrome.Add(visible);
		open.Reader.ThemeChanged += (_, _) => throw new InvalidOperationException("The theme listener failed.");

		await PostBridgeMessagesAsync(
			open.Reader,
			BridgeMessage("themeChanged", "{ theme: 'night' }"),
			BridgeMessage("chromeVisibilityChanged", "{ visible: true }"));
		await Wait.UntilAsync(() => errors.Count == 1 && chrome.Count == 1, () => $"both messages to be handled (errors: [{string.Join(" | ", errors)}], chrome: {chrome.Count})");

		Assert.Equal("The theme listener failed.", errors[0]);
		Assert.Equal([true], chrome);
	}

	[UIFact]
	public async Task DictionaryLookup_ShowsTheDefinitionAndCloseHidesIt()
	{
		OpenReader open = await OpenAsync(await ImportBookAsync());
		View definition = open.Reader.FindByName<View>("DefinitionOverlay");
		Label word = open.Reader.FindByName<Label>("DefinitionWordLabel");
		Label text = open.Reader.FindByName<Label>("DefinitionTextLabel");

		await SendBridgeMessageAsync(open.Reader, "dictionaryLookupRequested", "{ text: 'Book,' }");
		await Wait.UntilAsync(() => definition.IsVisible, "the definition card to open");
		Assert.Equal("book", word.Text, ignoreCase: true);
		Assert.False(string.IsNullOrWhiteSpace(text.Text));

		Button close = definition.GetVisualTreeDescendants().OfType<Button>().First();
		((IButtonController)close).SendClicked();
		await Wait.UntilAsync(() => !definition.IsVisible, "the definition card to close");

		await SendBridgeMessageAsync(open.Reader, "dictionaryLookupRequested", "{ text: 'zzqxqz' }");
		await Wait.UntilAsync(() => definition.IsVisible, "the not-found card to open");
		Assert.Equal("No definition found for “zzqxqz”.", text.Text);
	}

	[UIFact]
	public async Task RequestExit_ReturnsToThePreviousPage()
	{
		OpenReader open = await OpenAsync(await ImportBookAsync());

		await SendBridgeMessageAsync(open.Reader, "requestExit");

		await TestApp.WaitForPageAsync<LibraryPage>();
	}

	[UIFact]
	public async Task WindowLifecycle_SignedOut_KeepsTheReaderOpenWithoutPrompting()
	{
		OpenReader open = await OpenAsync(await ImportBookAsync());
		LoseFocus(open.Page);
		RegainFocus(open.Page);
		((IWindow)open.Page.Window!).Resumed();
		await Task.Delay(500);

		Assert.Empty(TestDialogs.Alerts);
		Assert.Same(open.Page, (await TestApp.GetShellAsync()).CurrentPage);
		Assert.False(open.Reader.FindByName<View>("LoadingOverlay").IsVisible);
	}

	// --- Synced reading positions (signed in against the fake Firebase server and Realtime Database) ---

	static async Task SignInAsync()
	{
		FakeRealtimeDatabase.Serve();
		FakeNetwork.Firebase.On(
			request => request.RequestUri!.AbsoluteUri.Contains("accounts:signInWithPassword", StringComparison.Ordinal),
			_ => FakeServer.Text(HttpStatusCode.OK, """{ "idToken": "id-1", "refreshToken": "refresh-1", "localId": "user-1", "expiresIn": "3600" }"""));
		FirebaseAuthResult result = await TestApp.GetService<IFirebaseAuthService>().SignInAsync("reader@example.com", "secret");
		Assert.True(result.Succeeded, result.ErrorMessage);
	}


	[UIFact]
	public async Task SyncedPosition_NewerOnAnotherDevice_AdvancesWhenAccepted()
	{
		await SignInAsync();
		BookSummary book = await ImportBookAsync();
		await TestApp.GetService<IBookCatalogService>().SaveLocatorAsync(book.Id, Chapter(1), 0, 1);
		FakeRealtimeDatabase.SetPosition(book.ContentHash, Chapter(3), DateTimeOffset.UtcNow.AddHours(1));
		TestDialogs.AnswerNextAlert(accept: true);

		OpenReader open = await OpenAsync(book);

		Assert.Equal("Continue from another device?", Assert.Single(TestDialogs.Alerts).Title);
		await WaitForChapterAsync(open, 3);
	}

	[UIFact]
	public async Task SyncedPosition_OlderOnAnotherDevice_StaysWhenDeclined()
	{
		await SignInAsync();
		BookSummary book = await ImportBookAsync();
		await TestApp.GetService<IBookCatalogService>().SaveLocatorAsync(book.Id, Chapter(2), 0, 1);
		FakeRealtimeDatabase.SetPosition(book.ContentHash, Chapter(4), DateTimeOffset.UtcNow.AddDays(-1));

		OpenReader open = await OpenAsync(book);

		Assert.Equal("Different reading position found", Assert.Single(TestDialogs.Alerts).Title);
		await WaitForChapterAsync(open, 2);
	}

	[UIFact]
	public async Task SyncedPosition_FirstOpenOnThisDevice_AdoptedWithoutPrompting()
	{
		await SignInAsync();
		BookSummary book = await ImportBookAsync();
		FakeRealtimeDatabase.SetPosition(book.ContentHash, Chapter(2), DateTimeOffset.UtcNow.AddHours(-1));

		OpenReader open = await OpenAsync(book);

		await WaitForChapterAsync(open, 2);
		Assert.Empty(TestDialogs.Alerts);
	}

	[UIFact]
	public async Task FirstOpen_SavesTheOpeningPositionWithoutSyncingIt()
	{
		await SignInAsync();
		BookSummary book = await ImportBookAsync();

		await OpenAsync(book);

		// A book with no position anywhere has one as soon as it opens, its first chapter, without a page turn. Where
		// the app opened it isn't a place the user read to, so it isn't synced: stamped now, other devices would take
		// it as the newest position.
		await Wait.UntilAsync(() => SavedBookAsync(book.Id).Result?.LocatorResourceHref == Chapter(1), "the opening position to be saved");
		await Task.Delay(TimeSpan.FromSeconds(6));
		Assert.Null(FakeRealtimeDatabase.GetPosition(book.ContentHash));
		Assert.DoesNotContain(FakeNetwork.Firebase.Requests, request => request.Method == HttpMethod.Put);
	}

	[UIFact]
	public async Task SyncedPosition_NewerAfterRefocus_JumpsWhenAccepted()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		LoseFocus(open.Page);

		// Saved while this device was in the background, where its stream was down: only the refocus check sees it.
		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(4), DateTimeOffset.UtcNow.AddHours(1), streamIt: false);
		TestDialogs.AnswerNextAlert(accept: true);
		RegainFocus(open.Page);

		await Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(4), "the reader to jump to the synced position", readerTimeout);
		Assert.Equal("Continue from another device?", Assert.Single(TestDialogs.Alerts).Title);

		// The same position again is not newer than the one just adopted.
		LoseFocus(open.Page);
		RegainFocus(open.Page);
		await Task.Delay(500);
		Assert.Single(TestDialogs.Alerts);
	}

	[UIFact]
	public async Task SyncedPosition_ChangedOnAnotherDeviceWhileOpen_JumpsWhenAccepted()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		TestDialogs.AnswerNextAlert(accept: true);

		// No refocus: the reader's watch on the position brings it in while the book is open.
		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(3), DateTimeOffset.UtcNow.AddMinutes(1));

		await Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(3), "the reader to jump to the synced position", readerTimeout);
		Assert.Equal("Continue from another device?", Assert.Single(TestDialogs.Alerts).Title);
	}

	[UIFact]
	public async Task SyncedPosition_ChangedOnAnotherDeviceAfterReopeningTheBook_JumpsWhenAccepted()
	{
		await SignInAsync();
		BookSummary book = await ImportBookAsync();
		await OpenAsync(book);

		// Opened again, as from the library. The slow lookup lets the page appear before the book has loaded, as on a
		// real network: the reader has to watch the book it opens, not the one it had open before.
		FakeRealtimeDatabase.ReadDelay = TimeSpan.FromSeconds(1);
		OpenReader open = await OpenAsync(book);
		TestDialogs.AnswerNextAlert(accept: true);
		FakeRealtimeDatabase.SetPosition(book.ContentHash, Chapter(3), DateTimeOffset.UtcNow.AddMinutes(1));

		await Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(3), "the reader to jump to the synced position", readerTimeout);
		Assert.Equal("Continue from another device?", Assert.Single(TestDialogs.Alerts).Title);
	}

	[UIFact]
	public async Task SyncedPosition_ChangedOnAnotherDeviceWhileOpen_StaysWhenDeclined()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		TestDialogs.AnswerNextAlert(accept: false);

		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(3), DateTimeOffset.UtcNow.AddMinutes(1));

		await Wait.UntilAsync(() => TestDialogs.Alerts.Count == 1, "the synced position to be offered", readerTimeout);
		Assert.Equal(Chapter(1), open.ViewModel.Locator.ResourceHref);
	}

	// The other device is still being read while this one's offer waits for an answer, and saves a position at every
	// page turn there. Each was offered in turn once the one before was answered: a prompt for every page turned.
	[UIFact]
	public async Task SyncedPositions_SavedWhileAnOfferWaits_AreCoveredByAcceptingIt()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		TaskCompletionSource<bool> answer = TestDialogs.HoldNextAlert();

		await SyncWhileAnOfferWaitsAsync(open);
		answer.SetResult(true);

		await Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(4), "the reader to jump to the newest synced position", readerTimeout);
		await Task.Delay(1000);
		Assert.Single(TestDialogs.Alerts);
	}

	[UIFact]
	public async Task SyncedPositions_SavedWhileAnOfferWaits_AreCoveredByDecliningIt()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		TaskCompletionSource<bool> answer = TestDialogs.HoldNextAlert();

		await SyncWhileAnOfferWaitsAsync(open);
		answer.SetResult(false);

		await Task.Delay(1000);
		Assert.Single(TestDialogs.Alerts);
		Assert.Equal(Chapter(1), open.ViewModel.Locator.ResourceHref);
	}

	/// <summary>Syncs a position from another device, and two more while the offer of the first is on screen.</summary>
	static async Task SyncWhileAnOfferWaitsAsync(OpenReader open)
	{
		DateTimeOffset now = DateTimeOffset.UtcNow;
		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(2), now.AddMinutes(1));
		await Wait.UntilAsync(() => TestDialogs.Alerts.Count == 1, "the synced position to be offered", readerTimeout);
		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(3), now.AddMinutes(2));
		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(4), now.AddMinutes(3));
		await Task.Delay(500);
	}

	// Offered while the app was in the background and answered once the user came back: the refocus check after it
	// compared with what this device knew when it lost focus, before the offer, and offered the same position again.
	// Where the reader landed is this device's page start, not the other device's character, so it didn't match.
	[UIFact]
	public async Task SyncedPosition_AnsweredAfterComingBack_IsNotOfferedAgainOnRefocus()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		LoseFocus(open.Page);
		TaskCompletionSource<bool> answer = TestDialogs.HoldNextAlert();
		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(3), DateTimeOffset.UtcNow.AddMinutes(1), charOffset: 5);
		await Wait.UntilAsync(() => TestDialogs.Alerts.Count == 1, "the synced position to be offered", readerTimeout);

		RegainFocus(open.Page);
		answer.SetResult(true);
		await Wait.UntilAsync(
			() => open.ViewModel.Locator is { ResourceHref: var href, CharOffset: not 5 } && href == Chapter(3),
			"the reader to report where it landed",
			readerTimeout);
		RegainFocus(open.Page);

		await Task.Delay(1000);
		Assert.Single(TestDialogs.Alerts);
	}

	[UIFact]
	public async Task ReadingPosition_PushedFromThisDevice_IsNotOfferedBack()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());

		await ReadOnToNextChapterAsync(open, 2);

		// The push (after the reader's debounce) comes straight back through the watch, as the database streams
		// every change to every watcher, this device included.
		await Wait.UntilAsync(
			() => FakeRealtimeDatabase.GetPosition(open.Book.ContentHash)?.Contains(Chapter(2), StringComparison.Ordinal) == true,
			"the position to be pushed",
			readerTimeout);
		await Task.Delay(1000);
		Assert.Empty(TestDialogs.Alerts);
		Assert.Equal(Chapter(2), open.ViewModel.Locator.ResourceHref);
	}

	[UIFact]
	public async Task SyncedPosition_Accepted_IsNotSyncedBack()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		TestDialogs.AnswerNextAlert(accept: true);

		// Part way into a page, as another device's position usually is: the reader lands on the page holding it and
		// reports that page's start, a different offset.
		FakeRealtimeDatabase.SetPosition(open.Book.ContentHash, Chapter(3), DateTimeOffset.UtcNow.AddMinutes(1), charOffset: 5);
		string? synced = FakeRealtimeDatabase.GetPosition(open.Book.ContentHash);
		await Wait.UntilAsync(() => open.ViewModel.Locator.ResourceHref == Chapter(3), "the reader to jump to the synced position", readerTimeout);

		// Where it landed is the other device's position, not a new one. Synced back, stamped now, the other device would
		// offer it back in turn, and the two would keep handing it to each other.
		await Task.Delay(TimeSpan.FromSeconds(6));
		Assert.Equal(synced, FakeRealtimeDatabase.GetPosition(open.Book.ContentHash));
		Assert.DoesNotContain(FakeNetwork.Firebase.Requests, request => request.Method == HttpMethod.Put);

		// Reading on from there is the user's, and is synced.
		await ReadOnToNextChapterAsync(open, 4);
		await Wait.UntilAsync(
			() => FakeRealtimeDatabase.GetPosition(open.Book.ContentHash)?.Contains(Chapter(4), StringComparison.Ordinal) == true,
			"the user's own move to be pushed",
			readerTimeout);
	}

	[UIFact]
	public async Task ReadingPosition_IsPushedWhenLeavingTheReader()
	{
		await SignInAsync();
		OpenReader open = await OpenAsync(await ImportBookAsync());
		await ReadOnToNextChapterAsync(open, 2);

		await SendBridgeMessageAsync(open.Reader, "requestExit");
		await TestApp.WaitForPageAsync<LibraryPage>();

		await Wait.UntilAsync(
			() => FakeRealtimeDatabase.GetPosition(open.Book.ContentHash)?.Contains(Chapter(2), StringComparison.Ordinal) == true,
			"the position to be pushed to the Realtime Database");
		Assert.Contains(
			$"/users/{FakeRealtimeDatabase.UserId}/positions/{open.Book.ContentHash}.json",
			FakeNetwork.Firebase.Requests.Last(request => request.Method == HttpMethod.Put).Url);
	}
}
