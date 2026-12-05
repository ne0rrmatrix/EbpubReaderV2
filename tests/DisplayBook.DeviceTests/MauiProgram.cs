using CommunityToolkit.Maui;
using DisplayBook.App;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Services.BookMetadata;
using DisplayBook.App.Services.Opds;
using DisplayBook.App.Services.Sync;
using DisplayBook.DeviceTests.Runners;
using DisplayBook.DeviceTests.Support;
using Microsoft.Maui.Controls.Internals;

namespace DisplayBook.DeviceTests;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		MauiAppBuilder builder = MauiApp.CreateBuilder();
		builder
			// DisplayBook.App's own registrations: platform setup, services, view models, pages
			// and Shell routes, so pages under test are created exactly as the app creates them.
			.AddDisplayBook()
			// The device-test runner (dotnet/maui's, as CommunityToolkit.Maui vendors it; see
			// tests/DisplayBook.DeviceTests.Runners). Started by XHarness (tools/device-tests), or on
			// Windows with a results-file argument, the headless runner runs the tests and writes xUnit
			// XML results. Started any other way (from the IDE, or by hand), the visual runner lists the
			// tests to run by hand.
			// Created when the runner first asks for it: on Android the instrumentation's arguments,
			// which carry TestFilter, are only certain to be there by then.
			.ConfigureTests(_ => new TestOptions { Assemblies = [typeof(MauiProgram).Assembly], SkipCategories = TestFilter.GetSkipCategories() })
			.UseHeadlessRunner(new HeadlessRunnerOptions { RequiresUIContext = true })
			.UseVisualRunner()
#pragma warning disable MCT001 // UseVisualRunner above calls UseMauiApp, which the analyzer can't see.
			.UseMauiCommunityToolkit();
#pragma warning restore MCT001

		builder.LogUnhandledExceptions();
		ReplaceExternalDependencies(builder.Services);
		return builder.Build();
	}

	/// <summary>
	/// Swaps out the parts of the app that reach beyond the device: the network (every named
	/// HttpClient goes to an in-memory <see cref="FakeServer"/>), the system file pickers, mDNS
	/// discovery, and on-screen dialogs (answered by <see cref="TestDialogs"/>). Registered after
	/// AddDisplayBook, so these win over the app's own registrations.
	/// </summary>
	static void ReplaceExternalDependencies(IServiceCollection services)
	{
		services.AddHttpClient(OpdsConstants.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new FakeServerHandler(FakeNetwork.Opds));
		services.AddHttpClient(SyncConstants.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new FakeServerHandler(FakeNetwork.Firebase));
		services.AddHttpClient(BookMetadataConstants.GoogleBooksClientName).ConfigurePrimaryHttpMessageHandler(() => new FakeServerHandler(FakeNetwork.GoogleBooks));
		services.AddHttpClient(BookMetadataConstants.OpenLibraryClientName).ConfigurePrimaryHttpMessageHandler(() => new FakeServerHandler(FakeNetwork.OpenLibrary));
		services.AddHttpClient(Microsoft.Extensions.Options.Options.DefaultName).ConfigurePrimaryHttpMessageHandler(() => new FakeServerHandler(FakeNetwork.Default));

		services.AddSingleton<IBookPickerService, FakeBookPicker>();
		services.AddSingleton<IBonjourDiscoveryService, FakeBonjourDiscovery>();

		services.AddKeyedSingleton<Func<Page, AlertArguments, Task<bool>>>(TestDialogs.AlertKey, (_, _) => TestDialogs.OnAlertAsync);
		services.AddKeyedSingleton<Func<Page, ActionSheetArguments, Task<string>>>(TestDialogs.ActionSheetKey, (_, _) => TestDialogs.OnActionSheetAsync);
		services.AddKeyedSingleton<Func<Page, PromptArguments, Task<string>>>(TestDialogs.PromptKey, (_, _) => TestDialogs.OnPromptAsync);
	}
}
