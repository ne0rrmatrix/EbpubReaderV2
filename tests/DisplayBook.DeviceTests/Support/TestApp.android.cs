namespace DisplayBook.DeviceTests.Support;

static partial class TestApp
{
	// Android can't open a second .NET MAUI window, so the shell takes over the app's only one: the
	// headless runner's test activity (a MauiAppCompatActivity, see the runner's MauiTestActivity) or,
	// in the visual runner, MainActivity. In the visual runner that replaces the runner's own page for
	// the rest of the session; restart the app to run more tests by hand.
	private static partial Window ShowInWindow(Shell shell)
	{
		Window window = Application.Current!.Windows[0];
		window.Page = shell;
		return window;
	}
}
