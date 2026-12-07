using DisplayBook.App.ViewModels;
using DisplayBook.Viewer.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Controls.PlatformConfiguration;
using Microsoft.Maui.Controls.PlatformConfiguration.iOSSpecific;

namespace DisplayBook.App.Views;

public partial class ReaderPage : ContentPage, IQueryAttributable
{
	readonly ReaderViewModel viewModel;
	readonly ILogger<ReaderPage> logger;
	Window? lifecycleWindow;

	public ReaderPage(ReaderViewModel viewModel, ILogger<ReaderPage> logger)
	{
		this.viewModel = viewModel;
		this.logger = logger;
		BindingContext = viewModel;
		InitializeComponent();
	}

	/// <summary>Sets up the system bars for reading where the platform needs it (Android: immersive bars in the reader theme's colors).</summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3251:Implementations should be provided for \"partial\" methods", Justification = "Only Android needs it (ReaderPage.android.cs); elsewhere the call is meant to do nothing.")]
	partial void EnterReaderSystemUi();

	/// <summary>Puts the app's own system bars back where <see cref="EnterReaderSystemUi"/> changed them.</summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3251:Implementations should be provided for \"partial\" methods", Justification = "Only Android needs it (ReaderPage.android.cs); elsewhere the call is meant to do nothing.")]
	partial void LeaveReaderSystemUi();

	/// <summary>Shows or hides the system bars with the reader's chrome, where the platform needs it (Android).</summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3251:Implementations should be provided for \"partial\" methods", Justification = "Only Android needs it (ReaderPage.android.cs); elsewhere the call is meant to do nothing.")]
	partial void SetReaderSystemBarsVisible(bool isVisible);

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "S3168:Async methods should not return void", Justification = "This method is part of interface contract.")]
	public async void ApplyQueryAttributes(IDictionary<string, object> query)
	{
		if (query.TryGetValue("id", out object? id) && id is string bookId && !string.IsNullOrWhiteSpace(bookId))
		{
			await viewModel.InitializeAsync(bookId);
		}
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3251:Implementations should be provided for \"partial\" methods", Justification = "The ReaderPage system-UI partial methods are implemented only on Android, by design.")]
	protected override void OnAppearing()
	{
		base.OnAppearing();
		EnterReaderSystemUi();
		// The reader's own JS/CSS starts in immersive (chrome-hidden) mode, so the native
		// status bar should start hidden to match rather than waiting for the first
		// chromeVisibilityChanged bridge message.
		this.On<iOS>().SetPrefersStatusBarHidden(StatusBarHiddenMode.True);
		Reader.LocationChanged += OnLocationChanged;
		Reader.ExitRequested += OnExitRequested;
		Reader.ChromeVisibilityChanged += OnReaderChromeVisibilityChanged;
		SubscribeToWindowLifecycle();
		viewModel.SyncedPositionAccepted += OnSyncedPositionAccepted;
		viewModel.WatchRemotePosition();
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3251:Implementations should be provided for \"partial\" methods", Justification = "The ReaderPage system-UI partial methods are implemented only on Android, by design.")]
	protected override void OnDisappearing()
	{
		Reader.LocationChanged -= OnLocationChanged;
		Reader.ExitRequested -= OnExitRequested;
		Reader.ChromeVisibilityChanged -= OnReaderChromeVisibilityChanged;
		UnsubscribeFromWindowLifecycle();
		viewModel.StopWatchingRemotePosition();
		viewModel.SyncedPositionAccepted -= OnSyncedPositionAccepted;
		this.On<iOS>().SetPrefersStatusBarHidden(StatusBarHiddenMode.Default);
		LeaveReaderSystemUi();
		_ = FlushPendingSyncAsync();
		base.OnDisappearing();
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "S1172:Unused method parameters should be removed", Justification = "It is an event handler")]
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3251:Implementations should be provided for \"partial\" methods", Justification = "The ReaderPage system-UI partial methods are implemented only on Android, by design.")]
	void OnReaderChromeVisibilityChanged(object? sender, bool isChromeVisible)
	{
		this.On<iOS>().SetPrefersStatusBarHidden(isChromeVisible ? StatusBarHiddenMode.False : StatusBarHiddenMode.True);
		SetReaderSystemBarsVisible(isChromeVisible);
	}

	/// <summary>
	/// Resumed is subscribed alongside Activated as a backstop: both fire when returning from the
	/// background on iOS/Android (WillEnterForeground/OnRestart then OnActivated/OnResume), and
	/// the view model ignores the second while the first is still checking. Activated alone
	/// covers Windows focus changes, where Resumed only fires on restore from minimized.
	/// </summary>
	void SubscribeToWindowLifecycle()
	{
		UnsubscribeFromWindowLifecycle();

		// The page's own Window can still be unset this early on some platforms (see the same
		// caveat in EpubReaderView.LoadCurrentPublicationAsync); the app has only the one.
		if ((Window ?? (Microsoft.Maui.Controls.Application.Current?.Windows is { Count: > 0 } windows ? windows[0] : null)) is not { } window)
		{
			logger.LogWarning("Reader page has no window to watch for focus changes; synced positions won't be checked on refocus.");
			return;
		}
		logger.LogInformation("Reader page subscribing to window lifecycle events for focus changes.");
		lifecycleWindow = window;
		window.Activated += OnWindowActivated;
		window.Resumed += OnWindowActivated;
		window.Deactivated += OnWindowDeactivated;
	}

	void UnsubscribeFromWindowLifecycle()
	{
		if (lifecycleWindow is null)
		{
			return;
		}

		lifecycleWindow.Activated -= OnWindowActivated;
		lifecycleWindow.Resumed -= OnWindowActivated;
		lifecycleWindow.Deactivated -= OnWindowDeactivated;
		lifecycleWindow = null;
	}

	/// <summary>
	/// The app is losing focus -- quite possibly because the user is about to pick the book up
	/// on another device -- so send the debounced position now rather than up to a few seconds
	/// later, when the OS may already have suspended the app.
	/// </summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "S1172:Unused method parameters should be removed", Justification = "It is an event handler")]
	async void OnWindowDeactivated(object? sender, EventArgs e)
	{
		viewModel.NoteAppDeactivated();
		await FlushPendingSyncAsync();
	}

	/// <summary>
	/// The app is back in the foreground: if the book was read further on another device in
	/// the meantime, offer to jump there (see ReaderViewModel.CheckForNewerRemotePositionAsync).
	/// </summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "S1172:Unused method parameters should be removed", Justification = "It is an event handler")]
	async void OnWindowActivated(object? sender, EventArgs e)
	{
		logger.LogInformation("Reader window regained focus; checking for a newer synced reading position.");
		try
		{
			if (await viewModel.CheckForNewerRemotePositionAsync() is { } locator)
			{
				logger.LogInformation("A newer synced reading position was found; jumping to it.");
				await Reader.SetLocatorAsync(locator);
			}
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "Could not check for a newer synced reading position.");
		}
	}

	/// <summary>
	/// The user accepted a position another device synced while this one had the book open (see
	/// ReaderViewModel.WatchRemotePosition): move the reader there.
	/// </summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "S1172:Unused method parameters should be removed", Justification = "It is an event handler")]
	async void OnSyncedPositionAccepted(object? sender, EpubLocator locator)
	{
		try
		{
			logger.LogInformation("Moving to a reading position synced from another device.");
			await Reader.SetLocatorAsync(locator);
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "Could not move to the synced reading position.");
		}
	}

	async Task FlushPendingSyncAsync()
	{
		try
		{
			await viewModel.FlushPendingSyncAsync();
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "Could not flush the pending reading-position sync.");
		}
	}

	async void OnLocationChanged(object? sender, ReaderLocationChangedEventArgs e)
	{
		if (sender is null)
		{
			return;
		}

		try
		{
			await viewModel.UpdateLocatorAsync(e.Locator, e.IsSetByApp);
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "Could not save the reader location.");
		}
	}

	async void OnExitRequested(object? sender, EventArgs e)
	{
		if (sender is null)
		{
			return;
		}

		try
		{
			await viewModel.ExitReaderCommand.ExecuteAsync(null);
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "Could not exit the reader.");
		}
	}
}