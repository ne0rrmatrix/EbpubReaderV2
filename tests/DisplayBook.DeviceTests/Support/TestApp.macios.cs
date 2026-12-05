using Microsoft.Maui.Platform;
using UIKit;

namespace DisplayBook.DeviceTests.Support;

// The headless runner's window on iOS and Mac Catalyst is not a .NET MAUI window
// (Application.Current.Windows is empty), so the shell gets a .NET MAUI window of its own in the
// runner's scene, as CommunityToolkit.Maui's MauiWindowHostTestBase hosts pages that need real
// navigation. Unlike there, the window stays for the whole run, like the shell window on the other
// platforms.
static partial class TestApp
{
	// UIKit leaves it to the app to keep a strong reference to its windows.
	static UIWindow? shellPlatformWindow;

	// Constructing an Application makes it Application.Current, which is where Shell.Current looks
	// for the shell and the shell's XAML looks for resources.
	static partial void PrepareShellApplication() => _ = new ShellHostApplication();

	private static partial Window ShowInWindow(Shell shell)
	{
		if (shellPlatformWindow is not null)
		{
			throw new InvalidOperationException("The shell already has a window; GetShellAsync reuses it.");
		}

		UIWindowScene scene = UIApplication.SharedApplication.ConnectedScenes.ToArray().OfType<UIWindowScene>().FirstOrDefault()
			?? throw new InvalidOperationException("The test app has no window scene.");
		UIWindow platformWindow = new(scene) { Frame = SceneBounds(scene) };
		ShellHostApplication application = (ShellHostApplication)Application.Current!;
		Window window = application.CreateWindowFor(shell);

		platformWindow.SetWindowHandler(window, new PlatformWindowMauiContext(new MauiContext(Services), platformWindow));
		((IWindow)window).Created();
		platformWindow.MakeKeyAndVisible();
		// .NET MAUI presents modal pages only in an activated window.
		((IWindow)window).Activated();

		shellPlatformWindow = platformWindow;
		return window;
	}

	// UIWindowScene.CoordinateSpace is obsolete from iOS and Mac Catalyst 26; the test app still runs on 15 and later.
	static CoreGraphics.CGRect SceneBounds(UIWindowScene scene) =>
		OperatingSystem.IsIOSVersionAtLeast(26) || OperatingSystem.IsMacCatalystVersionAtLeast(26)
			? scene.EffectiveGeometry.CoordinateSpace.Bounds
			: scene.CoordinateSpace.Bounds;

	/// <summary>Creates its window through <c>IApplication.CreateWindow</c>, the way .NET MAUI creates the window of a new scene.</summary>
	sealed class ShellHostApplication : Application
	{
		Page? pageOfTheNextWindow;

		public Window CreateWindowFor(Page page)
		{
			pageOfTheNextWindow = page;
			try
			{
				return (Window)((IApplication)this).CreateWindow(null);
			}
			finally
			{
				pageOfTheNextWindow = null;
			}
		}

		protected override Window CreateWindow(IActivationState? activationState) =>
			new(pageOfTheNextWindow ?? throw new InvalidOperationException($"Create the window with {nameof(CreateWindowFor)}."));
	}

	/// <summary>
	/// WindowHandler takes its platform view from the MauiContext, as from an app's window scope, so this
	/// context adds the window's own UIWindow to the app's services and handlers. It also forwards keyed
	/// lookups: MAUI checks for the keyed dialog services TestDialogs registers only when the window's
	/// services are an <see cref="IKeyedServiceProvider"/>, and shows real alerts otherwise.
	/// </summary>
	sealed class PlatformWindowMauiContext(IMauiContext context, UIWindow platformWindow) : IMauiContext, IKeyedServiceProvider
	{
		readonly IKeyedServiceProvider keyedServices = context.Services as IKeyedServiceProvider
			?? throw new InvalidOperationException("The app's services don't support keyed services, which TestDialogs needs.");

		IServiceProvider IMauiContext.Services => this;

		IMauiHandlersFactory IMauiContext.Handlers => context.Handlers;

		object? IServiceProvider.GetService(Type serviceType) => serviceType == typeof(UIWindow) ? platformWindow : context.Services.GetService(serviceType);

		object? IKeyedServiceProvider.GetKeyedService(Type serviceType, object? serviceKey) => keyedServices.GetKeyedService(serviceType, serviceKey);

		object IKeyedServiceProvider.GetRequiredKeyedService(Type serviceType, object? serviceKey) => keyedServices.GetRequiredKeyedService(serviceType, serviceKey);
	}
}
