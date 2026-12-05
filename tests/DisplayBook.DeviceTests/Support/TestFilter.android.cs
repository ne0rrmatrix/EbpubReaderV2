using DisplayBook.DeviceTests.Runners.HeadlessRunner;

namespace DisplayBook.DeviceTests.Support;

static partial class TestFilter
{
	// xharness android test --arg=TestFilter=... becomes an instrumentation argument. Started without the
	// instrumentation (the visual runner), there is none.
	private static partial string? Read() => MauiTestInstrumentation.Current?.Arguments?.GetString("TestFilter");
}
