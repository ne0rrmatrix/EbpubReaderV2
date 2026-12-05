using CommunityToolkit.Maui;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Services;
using DisplayBook.App.Services.BookMetadata;
using DisplayBook.App.Services.Opds;
using DisplayBook.App.Services.Sync;
using DisplayBook.App.ViewModels;
using DisplayBook.App.Views;
using DisplayBook.Viewer;
using Microsoft.Extensions.Logging;

#if MAUI_DEVFLOW
using Microsoft.Maui.DevFlow.Agent;
#endif

namespace DisplayBook.App;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		MauiAppBuilder builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.UseMauiCommunityToolkit()
			.AddDisplayBook();

#if MAUI_DEVFLOW
		builder.AddMauiDevFlowAgent();

		// The agent adds a handler to every HttpClient that reads each whole response so it can record it. Two clients
		// can't go through it. The sync client's watch on the open book's position is a stream that never ends, so its
		// request never completes and no position from another device ever arrives. The catalog client's feeds can be
		// megabytes (Calibre's "By Newest" lists the whole library), and books download through it: the agent's read
		// of a large response failed partway, it ignored the failure, and the app was left with a half-read response
		// it couldn't read again ("The stream was already consumed"). Registered after the agent, so these run after
		// it has added its handler.
		RemoveDevFlowHttpHandler(builder.Services.AddHttpClient(SyncConstants.HttpClientName));
		RemoveDevFlowHttpHandler(builder.Services.AddHttpClient(OpdsConstants.HttpClientName));
#endif

#if DEBUG
		builder.Logging.AddDebug();

		// HttpClient logs four Information lines per request. A batch download issues one request
		// per book, and writing to the debug output is synchronous, so at a couple of thousand
		// books the logging alone becomes a throughput problem — and it buries our own lines.
		builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
#endif

		return builder.Build();
	}

#if MAUI_DEVFLOW
	static void RemoveDevFlowHttpHandler(IHttpClientBuilder client) =>
		client.ConfigureAdditionalHttpMessageHandlers(static (handlers, _) =>
		{
			for (int index = handlers.Count - 1; index >= 0; index--)
			{
				if (handlers[index].GetType().Name == "DevFlowHttpHandler")
				{
					handlers.RemoveAt(index);
				}
			}
		});
#endif

	/// <summary>
	/// Everything the app registers apart from the <see cref="App"/> itself and the
	/// CommunityToolkit (whose analyzer requires <c>UseMauiCommunityToolkit</c> to be chained to
	/// <c>UseMauiApp</c>): platform setup, services, view models, pages and their Shell routes.
	/// The device tests (tests/DisplayBook.DeviceTests) call this too, so the pages they host are
	/// created from the same registrations the app uses.
	/// </summary>
	public static MauiAppBuilder AddDisplayBook(this MauiAppBuilder builder)
	{
		builder
			.UseDisplayBookViewer()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		builder.Services.AddSingleton<AppShell>();
		builder.Services.AddSingleton<IBookCatalogService, BookCatalogService>();
		// Signs requests in to the servers that need it (feeds, covers and downloads), with the saved credentials.
		builder.Services.AddTransient<OpdsAuthenticationHandler>();
		builder.Services.AddSingleton<OpdsCoverImages>();
		builder.Services.AddHttpClient(OpdsConstants.HttpClientName)
			.ConfigureHttpClient(client => client.Timeout = OpdsConstants.HttpClientTimeout)
			.AddHttpMessageHandler<OpdsAuthenticationHandler>();
		builder.Services.AddHttpClient<IOpdsParserService, OpdsParserService>(OpdsConstants.HttpClientName);
		builder.Services.AddSingleton<IBonjourDiscoveryService, BonjourDiscoveryService>();
		builder.Services.AddSingleton<IOpdsServerRepository, OpdsServerRepository>();
		builder.Services.AddSingleton<IOpdsCatalogCache, OpdsCatalogCache>();
		builder.Services.AddSingleton<IDownloadQueueService, DownloadQueueService>();
		// The download popup's view model is a singleton so the popup can be dismissed and
		// reopened from any page without losing the running queue; the popup itself is transient.
		builder.Services.AddSingleton<DownloadCenterViewModel>();
		builder.Services.AddTransientPopup<DownloadProgressPopup>();
		builder.Services.AddSingleton<IBookDatabase, BookDatabase>();
		builder.Services.AddSingleton<IBookPickerService, BookPickerService>();
		builder.Services.AddSingleton<IBookImportService, BookImportService>();
		builder.Services.AddHttpClient(BookMetadataConstants.GoogleBooksClientName)
			.ConfigureHttpClient(client => client.Timeout = BookMetadataConstants.HttpClientTimeout);
		builder.Services.AddHttpClient(BookMetadataConstants.OpenLibraryClientName)
			.ConfigureHttpClient(client =>
			{
				client.Timeout = BookMetadataConstants.HttpClientTimeout;
				client.DefaultRequestHeaders.UserAgent.ParseAdd(BookMetadataConstants.OpenLibraryUserAgent);
			});
		builder.Services.AddSingleton(sp =>
			new GoogleBooksClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(BookMetadataConstants.GoogleBooksClientName)));
		builder.Services.AddSingleton(sp =>
			new OpenLibraryClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(BookMetadataConstants.OpenLibraryClientName)));
		builder.Services.AddSingleton<IBookMetadataService, BookMetadataService>();
		builder.Services.AddHttpClient(SyncConstants.HttpClientName)
			.ConfigureHttpClient(client => client.Timeout = SyncConstants.HttpClientTimeout);
		builder.Services.AddSingleton<IFirebaseAuthService>(sp =>
			new FirebaseAuthService(
				sp.GetRequiredService<IHttpClientFactory>().CreateClient(SyncConstants.HttpClientName),
				sp.GetRequiredService<ILogger<FirebaseAuthService>>()));
		builder.Services.AddSingleton<IPositionSyncService>(sp =>
			new PositionSyncService(
				sp.GetRequiredService<IHttpClientFactory>().CreateClient(SyncConstants.HttpClientName),
				sp.GetRequiredService<IFirebaseAuthService>(),
				sp.GetRequiredService<ILogger<PositionSyncService>>()));
		builder.Services.AddSingleton<IOpdsEntryStagingCache, OpdsEntryStagingCache>();
		builder.Services.AddSingletonWithShellRoute<LibraryPage, LibraryViewModel>("library");
		builder.Services.AddSingleton<AppShell>();
		builder.Services.AddTransientWithShellRoute<BookDetailsPage, BookDetailsViewModel>("Details");
		builder.Services.AddTransientWithShellRoute<ReaderPage, ReaderViewModel>("reader");
		builder.Services.AddTransientWithShellRoute<OpdsServersPage, OpdsServersViewModel>("opds/servers");
		builder.Services.AddTransientWithShellRoute<OpdsServerEditPage, OpdsServerEditViewModel>("opds/server");
		builder.Services.AddTransientWithShellRoute<OpdsCatalogPage, OpdsCatalogViewModel>("opds/catalog");
		builder.Services.AddTransientWithShellRoute<OpdsBookPage, OpdsBookViewModel>("opds/book");
		builder.Services.AddTransientWithShellRoute<SettingsPage, SettingsViewModel>("settings");

		return builder;
	}
}