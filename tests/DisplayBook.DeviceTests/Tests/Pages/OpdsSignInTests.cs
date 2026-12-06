using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;
using DisplayBook.App.ViewModels;
using DisplayBook.App.Views;
using DisplayBook.DeviceTests.Support;

namespace DisplayBook.DeviceTests.Tests.Pages;

/// <summary>
/// Servers that ask for a sign-in (<see cref="FakeSignIn"/> in front of <see cref="FakeCalibre"/>): the catalog, its
/// covers and its downloads signed in with the saved credentials, and the pages that save them.
/// </summary>
[Category(TestCategory.OpdsSignIn)]
public class OpdsSignInTests : OpdsPageTest
{
	const string serverId = "desk";

	static IOpdsServerRepository Servers => TestApp.GetService<IOpdsServerRepository>();

	static Task<OpdsServer> SaveServerAsync(string? userName = FakeSignIn.UserName, string? password = FakeSignIn.Password, string? apiKey = null) =>
		Servers.AddAsync(new OpdsServer { Id = serverId, Name = "Desk", Url = FakeCalibre.Root, Username = userName, Password = password, ApiKey = apiKey });

	static int RequestsFor(string url) => FakeNetwork.Opds.Requests.Count(request => request.Url == url);

	static async Task<OpdsServersViewModel> OpenServersAsync()
	{
		await TestApp.GetShellAsync();
		await TestApp.ResetNavigationAsync();
		OpdsServersPage page = await TestApp.GoToAsync<OpdsServersPage>("opds/servers");
		return page.ViewModel;
	}

	static async Task<OpdsServerEditViewModel> OpenEditorAsync(OpdsServersViewModel servers)
	{
		await Wait.UntilAsync(() => servers.Saved.Count == 1, "the saved servers to load");
		await servers.Saved[0].EditCommand.ExecuteAsync(null);
		OpdsServerEditPage page = await TestApp.WaitForPageAsync<OpdsServerEditPage>();
		await Wait.UntilAsync(() => page.ViewModel.IsLoaded, "the server to load in the editor");
		return page.ViewModel;
	}

	// Calibre over plain HTTP asks for Digest. The first request is answered after its challenge; later ones are
	// answered up front, until the server issues a new nonce.
	[UIFact]
	public async Task Digest_AnswersTheChallengeThenSignsInUpFront()
	{
		FakeSignIn signIn = FakeSignIn.Digest();
		await SaveServerAsync();

		OpdsCatalogViewModel catalog = await OpenCatalogAsync();

		Assert.Null(catalog.StatusMessage);
		Assert.Equal(["Elric of Melniboné", "The Sailor on the Seas of Fate", "Only In Mobi"], Titles(catalog));
		Assert.Equal(1, signIn.Challenges);
		Assert.Equal(2, RequestsFor(FakeCalibre.Root));
		Assert.Equal(1, RequestsFor(FakeCalibre.Newest));

		await OpenSectionAsync(catalog, "By Authors");
		Assert.Equal(["Michael Moorcock", "Frank Herbert"], Titles(catalog));
		Assert.Equal((1, 1), (signIn.Challenges, RequestsFor(FakeCalibre.Authors)));

		signIn.ExpireNonce();
		await OpenFolderAsync(catalog, "Michael Moorcock");
		Assert.Equal(["The Weird of the White Wolf"], Titles(catalog));
		Assert.Equal(2, signIn.Challenges);
		Assert.Equal(["/opds", "/opds/newest", "/opds/authors", "/opds/newest?offset=3"], signIn.Accepted.Where(path => path.StartsWith("/opds", StringComparison.Ordinal)));
	}

	[UIFact]
	public async Task Basic_SignsIn()
	{
		FakeSignIn signIn = FakeSignIn.Basic();
		await SaveServerAsync();

		OpdsCatalogViewModel catalog = await OpenCatalogAsync();

		Assert.Null(catalog.StatusMessage);
		Assert.Equal(3, catalog.Entries.Count);
		Assert.Contains("/opds/newest", signIn.Accepted);
	}

	[UIFact]
	public async Task ApiKey_IsSentAsABearerToken()
	{
		FakeSignIn signIn = FakeSignIn.Bearer("key-123");
		await SaveServerAsync(userName: null, password: null, apiKey: "key-123");

		OpdsCatalogViewModel catalog = await OpenCatalogAsync();

		Assert.Null(catalog.StatusMessage);
		Assert.Equal(3, catalog.Entries.Count);
		Assert.Equal(0, signIn.Challenges);
	}

	[UIFact]
	public async Task NoSignInSaved_SaysTheServerNeedsOne()
	{
		FakeSignIn signIn = FakeSignIn.Digest();
		await SaveServerAsync(userName: null, password: null);

		OpdsCatalogViewModel catalog = await OpenCatalogAsync();

		Assert.Equal(OpdsCatalogViewModel.UnauthorizedMessage, catalog.StatusMessage);
		Assert.Empty(catalog.Entries);
		Assert.Equal((1, 1), (signIn.Challenges, RequestsFor(FakeCalibre.Root)));
	}

	// A wrong password is tried once, not again and again.
	[UIFact]
	public async Task WrongPassword_IsTriedOnceThenReported()
	{
		FakeSignIn signIn = FakeSignIn.Digest();
		await SaveServerAsync(password: "not the password");

		OpdsCatalogViewModel catalog = await OpenCatalogAsync();

		Assert.Equal(OpdsCatalogViewModel.UnauthorizedMessage, catalog.StatusMessage);
		Assert.Equal((2, 2), (signIn.Challenges, RequestsFor(FakeCalibre.Root)));
		Assert.Empty(signIn.Accepted);
	}

	[UIFact]
	public async Task Download_SignsIn()
	{
		FakeSignIn signIn = FakeSignIn.Digest();
		await SaveServerAsync();
		OpdsCatalogViewModel catalog = await OpenCatalogAsync(FakeCalibre.Newest, "Newest");
		await catalog.Entries.Single(entry => entry.Title == "Elric of Melniboné").OpenCommand.ExecuteAsync(null);
		OpdsBookPage page = await TestApp.WaitForPageAsync<OpdsBookPage>();
		await Wait.UntilAsync(() => page.ViewModel.Title == "Elric of Melniboné" && !page.ViewModel.IsLoading, "the book details to load");

		Task download = page.ViewModel.DownloadCommand.ExecuteAsync(page.ViewModel.DownloadLinks[0]);
		await FinishDownloadsAsync(expected: 1);
		await download;

		Assert.Equal(["Elric of Melniboné"], await LibraryTitlesAsync());
		Assert.Contains(new Uri(FakeCalibre.Download(1)).PathAndQuery, signIn.Accepted);
	}

	// MAUI's image loader can't sign in, so a protected server's covers load through the catalog's client; covers from
	// a server with no sign-in still go to MAUI's loader (and its cache).
	[UIFact]
	public async Task Covers_SignInWhereTheServerNeedsIt()
	{
		byte[] image = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
		const string coverUrl = "http://calibre.test:8080/get/cover/1/Calibre_Library";
		FakeNetwork.Opds.OnUrl(coverUrl, _ => FakeServer.Bytes(image, "image/png"));
		FakeSignIn signIn = FakeSignIn.Digest();
		await SaveServerAsync();
		OpdsCatalogViewModel catalog = await OpenCatalogAsync();
		CatalogEntryModel elric = catalog.Entries[0];
		Assert.Equal(coverUrl, elric.CoverUrl);

		StreamImageSource cover = Assert.IsType<StreamImageSource>(elric.Cover);
		Assert.Same(cover, elric.Cover);
		using MemoryStream loaded = new();
		using (Stream stream = await cover.Stream(CancellationToken.None))
		{
			await stream.CopyToAsync(loaded);
		}

		Assert.Equal(image, loaded.ToArray());
		Assert.Contains("/get/cover/1/Calibre_Library", signIn.Accepted);
		UriImageSource elsewhere = Assert.IsType<UriImageSource>(catalog.CoverImages.For("http://elsewhere.test/cover.jpg"));
		Assert.Equal(new Uri("http://elsewhere.test/cover.jpg"), elsewhere.Uri);
		Assert.Null(catalog.CoverImages.For(null));
	}

	[UIFact]
	public async Task Editor_SavesTheSignIn()
	{
		await SaveServerAsync(userName: null, password: null);
		OpdsServersViewModel servers = await OpenServersAsync();
		await Wait.UntilAsync(() => servers.Saved.Count == 1, "the saved servers to load");
		Assert.False(servers.Saved[0].HasSignIn);
		OpdsServerDisplayModel before = servers.Saved[0];

		OpdsServerEditViewModel editor = await OpenEditorAsync(servers);
		Assert.Equal(("Desk", FakeCalibre.Root, "", "", ""), (editor.Name, editor.Url, editor.UserName, editor.Password, editor.ApiKey));
		editor.UserName = $" {FakeSignIn.UserName} ";
		editor.Password = FakeSignIn.Password;
		await editor.SaveCommand.ExecuteAsync(null);

		await TestApp.WaitForPageAsync<OpdsServersPage>();
		OpdsServer saved = Servers.GetById(serverId)!;
		Assert.Equal((FakeSignIn.UserName, FakeSignIn.Password, null), (saved.Username, saved.Password, saved.ApiKey));
		await Wait.UntilAsync(() => servers.Saved.Count == 1 && !ReferenceEquals(servers.Saved[0], before), "the saved servers to reload");
		Assert.True(servers.Saved[0].HasSignIn);

		// The saved sign-in now opens the catalog.
		FakeSignIn.Digest();
		await servers.Saved[0].OpenCommand.ExecuteAsync(null);
		OpdsCatalogPage catalog = await TestApp.WaitForPageAsync<OpdsCatalogPage>();
		await Wait.UntilAsync(() => catalog.ViewModel.Entries.Count == 3, "the catalog to load");
	}

	// A password without a user name isn't kept; an address that isn't one isn't saved; Cancel saves nothing.
	[UIFact]
	public async Task Editor_ChecksWhatItSaves()
	{
		await SaveServerAsync();
		OpdsServersViewModel servers = await OpenServersAsync();
		OpdsServerEditViewModel editor = await OpenEditorAsync(servers);
		Assert.Equal((FakeSignIn.UserName, FakeSignIn.Password), (editor.UserName, editor.Password));

		editor.Url = "my calibre";
		await editor.SaveCommand.ExecuteAsync(null);
		Assert.StartsWith("Enter a valid http(s) URL", editor.StatusMessage);
		Assert.IsType<OpdsServerEditPage>(Shell.Current.CurrentPage);

		editor.Url = " http://calibre.test:8080/opds/ ";
		editor.Name = " ";
		editor.UserName = " ";
		editor.ApiKey = " key-123 ";
		await editor.SaveCommand.ExecuteAsync(null);
		await TestApp.WaitForPageAsync<OpdsServersPage>();
		OpdsServer saved = Servers.GetById(serverId)!;
		Assert.Equal(("calibre.test", "http://calibre.test:8080/opds/"), (saved.Name, saved.Url));
		Assert.Equal((null, null, "key-123"), (saved.Username, saved.Password, saved.ApiKey));

		editor = await OpenEditorAsync(servers);
		editor.ApiKey = "changed";
		await editor.CancelCommand.ExecuteAsync(null);
		await TestApp.WaitForPageAsync<OpdsServersPage>();
		Assert.Equal("key-123", Servers.GetById(serverId)!.ApiKey);
	}

	// A server found on the network that was saved before, under another id: its row's Edit opens the saved profile.
	[UIFact]
	public async Task Editor_FromADiscoveredRow_EditsTheSavedProfile()
	{
		await SaveServerAsync(userName: null, password: null);
		FakeBonjourDiscovery discovery = (FakeBonjourDiscovery)TestApp.GetService<IBonjourDiscoveryService>();
		OpdsServersViewModel servers = await OpenServersAsync();
		await servers.ToggleDiscoveryCommand.ExecuteAsync(null);
		discovery.RaiseDiscovered(new OpdsServer { Id = "found", Name = "Books in calibre", Url = FakeCalibre.Root, Type = ServerType.Discovered }, isNew: true);
		await Wait.UntilAsync(() => servers.Discovered.Count == 1, "the discovered server to be listed");

		await servers.Discovered[0].EditCommand.ExecuteAsync(null);
		OpdsServerEditPage page = await TestApp.WaitForPageAsync<OpdsServerEditPage>();
		Assert.True(page.ViewModel.IsLoaded, page.ViewModel.StatusMessage);
		Assert.Equal("Desk", page.ViewModel.Name);
		page.ViewModel.UserName = FakeSignIn.UserName;
		page.ViewModel.Password = FakeSignIn.Password;
		await page.ViewModel.SaveCommand.ExecuteAsync(null);

		await TestApp.WaitForPageAsync<OpdsServersPage>();
		OpdsServer saved = Assert.Single(await Servers.GetAllAsync());
		Assert.Equal((serverId, FakeSignIn.UserName), (saved.Id, saved.Username));
	}

	[UIFact]
	public async Task Editor_ForAServerRemovedMeanwhile_SaysSo()
	{
		await TestApp.GetShellAsync();
		await TestApp.ResetNavigationAsync();

		OpdsServerEditPage page = await TestApp.GoToAsync<OpdsServerEditPage>("opds/server?id=gone");

		Assert.Equal("This server is no longer saved.", page.ViewModel.StatusMessage);
		Assert.False(page.ViewModel.SaveCommand.CanExecute(null));
	}

	[UIFact]
	public async Task AddManual_WithASignIn_SavesItAndSignsIn()
	{
		FakeSignIn signIn = FakeSignIn.Digest();
		OpdsServersViewModel servers = await OpenServersAsync();
		servers.ManualUrl = FakeCalibre.Root;
		servers.ManualUserName = $" {FakeSignIn.UserName} ";
		servers.ManualPassword = FakeSignIn.Password;

		await servers.AddManualCommand.ExecuteAsync(null);

		OpdsCatalogPage catalog = await TestApp.WaitForPageAsync<OpdsCatalogPage>();
		await Wait.UntilAsync(() => catalog.ViewModel.Entries.Count == 3, () => $"the catalog to load ({catalog.ViewModel.StatusMessage})");
		OpdsServer saved = Assert.Single(await Servers.GetAllAsync());
		Assert.Equal((FakeSignIn.UserName, FakeSignIn.Password), (saved.Username, saved.Password));
		Assert.Equal(("", ""), (servers.ManualUserName, servers.ManualPassword));
		Assert.Contains("/opds", signIn.Accepted);
	}

	// A server already saved (found on the network, say) is given the sign-in entered with its address.
	[UIFact]
	public async Task AddManual_ForASavedServer_GivesItTheSignIn()
	{
		await Servers.AddAsync(new OpdsServer { Id = serverId, Name = "Found", Url = FakeCalibre.Root, Type = ServerType.Discovered });
		FakeSignIn.Digest();
		OpdsServersViewModel servers = await OpenServersAsync();
		servers.ManualUrl = FakeCalibre.Root;
		servers.ManualUserName = FakeSignIn.UserName;
		servers.ManualPassword = FakeSignIn.Password;

		await servers.AddManualCommand.ExecuteAsync(null);

		OpdsCatalogPage catalog = await TestApp.WaitForPageAsync<OpdsCatalogPage>();
		await Wait.UntilAsync(() => catalog.ViewModel.Entries.Count == 3, "the catalog to load");
		OpdsServer saved = Assert.Single(await Servers.GetAllAsync());
		Assert.Equal(("Found", ServerType.Discovered, FakeSignIn.UserName, FakeSignIn.Password), (saved.Name, saved.Type, saved.Username, saved.Password));
	}
}
