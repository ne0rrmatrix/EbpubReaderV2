using AndroidX.Core.View;

namespace DisplayBook.App.Views;

public partial class ReaderPage
{
	WindowInsetsControllerCompat? readerInsetsController;
	bool readerSystemUiConfigured;
	string readerTheme = "sepia";

	partial void EnterReaderSystemUi()
	{
		ConfigureReaderSystemUi();
		Reader.ThemeChanged += OnReaderThemeChanged;
	}

	partial void LeaveReaderSystemUi()
	{
		Reader.ThemeChanged -= OnReaderThemeChanged;
		RestoreSystemUi();
	}

	partial void SetReaderSystemBarsVisible(bool isVisible)
	{
		if (readerInsetsController is not { } controller)
		{
			return;
		}

		int systemBars = WindowInsetsCompat.Type.SystemBars();
		if (isVisible)
		{
			controller.Show(systemBars);
		}
		else
		{
			controller.Hide(systemBars);
		}
	}

	void ConfigureReaderSystemUi()
	{
		Android.Views.Window? window = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.Window;
		if (window?.DecorView is not { } decorView || readerSystemUiConfigured)
		{
			return;
		}

		if (WindowCompat.GetInsetsController(window, decorView) is not { } controller)
		{
			return;
		}

		readerInsetsController = controller;
		controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;

		SetStatusBarColor(window);
		UpdateStatusBarAppearance();

		// The reader's own JS/CSS starts in immersive (chrome-hidden) mode, so the native
		// system bars should start hidden too, matching the iOS SetPrefersStatusBarHidden
		// call in OnAppearing rather than waiting for the first chromeVisibilityChanged
		// bridge message.
		readerInsetsController.Hide(WindowInsetsCompat.Type.SystemBars());
		readerSystemUiConfigured = true;
	}

	void OnReaderThemeChanged(object? sender, string theme)
	{
		readerTheme = theme;
		Android.Views.Window? window = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.Window;
		if (window is not null && readerSystemUiConfigured)
		{
			SetStatusBarColor(window);
			UpdateStatusBarAppearance();
		}
	}

	void SetStatusBarColor(Android.Views.Window window)
	{
		if (OperatingSystem.IsAndroidVersionAtLeast(35))
		{
			return;
		}

		Android.Graphics.Color color = readerTheme.Equals("night", StringComparison.OrdinalIgnoreCase)
			? Android.Graphics.Color.Rgb(28, 36, 48)
			: Android.Graphics.Color.Rgb(246, 241, 232);
		window.SetStatusBarColor(color);
		window.SetNavigationBarColor(color);
	}

	void UpdateStatusBarAppearance()
	{
		if (readerInsetsController is not { } controller)
		{
			return;
		}

		bool useDarkIcons = !readerTheme.Equals("night", StringComparison.OrdinalIgnoreCase);
		controller.AppearanceLightStatusBars = useDarkIcons;
		controller.AppearanceLightNavigationBars = useDarkIcons;
	}

	void RestoreSystemUi()
	{
		if (!readerSystemUiConfigured)
		{
			return;
		}

		readerInsetsController?.Show(WindowInsetsCompat.Type.SystemBars());
		readerInsetsController = null;
		readerSystemUiConfigured = false;

		// Recompute the app's normal status/nav bar color, icon appearance, and cutout
		// handling from the live app theme (MainActivity.ConfigureSystemBars) rather than
		// replaying a snapshot captured at reader-entry time - a stale snapshot is what
		// previously left the bar showing the reader's last color/icon scheme (e.g. light
		// sepia icons) over a since-changed, possibly dark-mode, app theme.
		(Microsoft.Maui.ApplicationModel.Platform.CurrentActivity as MainActivity)?.ConfigureSystemBars();
	}
}
