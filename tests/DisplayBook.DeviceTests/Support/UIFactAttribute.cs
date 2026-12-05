using Xunit.Abstractions;
using Xunit.Sdk;

namespace DisplayBook.DeviceTests.Support;

/// <summary>
/// A fact that runs on the UI thread: the test class's constructor, the test, and its
/// <see cref="IAsyncLifetime"/> and <see cref="IDisposable"/> cleanup. Awaits inside it resume on
/// the UI thread too, so pages, bindings and handlers can be used directly.
/// </summary>
[XunitTestCaseDiscoverer("DisplayBook.DeviceTests.Support.UIFactDiscoverer", "DisplayBook.DeviceTests")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class UIFactAttribute : FactAttribute;

/// <summary>Creates a <see cref="UITestCase"/> for each <see cref="UIFactAttribute"/>.</summary>
public sealed class UIFactDiscoverer(IMessageSink diagnosticMessageSink) : FactDiscoverer(diagnosticMessageSink)
{
	protected override IXunitTestCase CreateTestCase(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute) =>
		new UITestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod);
}

/// <summary>A test case that xUnit runs on the UI thread (<see cref="MainThread"/>).</summary>
public sealed class UITestCase : XunitTestCase
{
	/// <summary>For xUnit's deserializer only.</summary>
	[Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
	public UITestCase()
	{
	}

	public UITestCase(IMessageSink diagnosticMessageSink, Xunit.Sdk.TestMethodDisplay defaultMethodDisplay, Xunit.Sdk.TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod)
		: base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
	{
	}

	public override Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus, object[] constructorArguments, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource) =>
		MainThread.InvokeOnMainThreadAsync(() => base.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource));
}
