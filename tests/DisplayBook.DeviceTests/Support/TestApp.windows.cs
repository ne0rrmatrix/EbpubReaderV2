namespace DisplayBook.DeviceTests.Support;

static partial class TestApp
{
	// Started with a results file (tools/device-tests/windows.ps1), the headless runner runs inside the visual
	// runner's .NET MAUI app, which needs its window only to start the run. The shell takes that window over, as on
	// Android: with a second window, Shell.Current picks whichever window is activated, and throws when the shell's
	// isn't (when another app on the desktop has the focus). Started by hand, the visual runner keeps its window and
	// the shell gets a second one.
	private static partial Window ShowInWindow(Shell shell)
	{
		bool headless = Environment.GetCommandLineArgs().Length > 1;
		if (headless)
		{
			Window runnerWindow = Application.Current!.Windows[0];
			runnerWindow.Page = shell;
			return runnerWindow;
		}

		Window window = new(shell) { Title = "DisplayBook (device tests)" };
		Application.Current!.OpenWindow(window);
		return window;
	}
}
