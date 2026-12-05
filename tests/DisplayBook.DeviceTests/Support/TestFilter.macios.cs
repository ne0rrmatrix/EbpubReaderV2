using Foundation;

namespace DisplayBook.DeviceTests.Support;

static partial class TestFilter
{
	// xharness apple test --set-env=TestFilter=... sets it in the app's process environment.
	private static partial string? Read() =>
		NSProcessInfo.ProcessInfo.Environment.TryGetValue(new NSString("TestFilter"), out NSObject? value) ? value?.ToString() : null;
}
