using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Services;
using DisplayBook.App.Services.Sync;
using DisplayBook.DeviceTests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace DisplayBook.DeviceTests.Tests;

/// <summary>
/// Sign-in and reading-position sync against the real Firebase project (<see cref="FirebaseOptions.DatabaseUrl"/>),
/// where every other test uses <see cref="FakeFirebase"/> or stubbed HTTP. These check that the project still
/// works the way the app expects: email/password sign-in is enabled, tokens refresh, positions round-trip through
/// the Realtime Database and reach a device that's watching, and database.rules.json keeps each user's positions
/// to that user. Each test signs up throwaway accounts and deletes them, and the positions they wrote, when it
/// ends. Skipped without a Web API key, as on CI.
/// </summary>
[Category(TestCategory.FirebaseLive)]
public sealed class FirebaseLiveTests : AppDataTest
{
#pragma warning disable S1075 // The same endpoints FirebaseAuthService and PositionSyncService call.
	const string identityToolkitUrl = "https://identitytoolkit.googleapis.com/v1/accounts";
#pragma warning restore S1075
	const string password = "DisplayBook-test-1";

	static readonly HttpClient http = new();

	readonly List<TestAccount> accounts = [];
	readonly List<IDisposable> services = [];

	sealed record TestAccount(string Email, List<string> ContentHashes);

	public override async Task DisposeAsync()
	{
		foreach (IDisposable service in services)
		{
			service.Dispose();
		}

		foreach (TestAccount account in accounts)
		{
			await DeleteAccountAsync(account);
		}

		await base.DisposeAsync();
	}

	/// <summary>A new email address for an account this test signs up, deleted when the test ends.</summary>
	TestAccount NewAccount()
	{
		TestAccount account = new($"displaybook-devicetest-{Guid.NewGuid():N}@example.com", []);
		accounts.Add(account);
		return account;
	}

	FirebaseAuthService CreateAuthService()
	{
		FirebaseAuthService service = new(http, NullLogger<FirebaseAuthService>.Instance);
		services.Add(service);
		return service;
	}

	PositionSyncService CreateSyncService(IFirebaseAuthService authService)
	{
		PositionSyncService service = new(http, authService, NullLogger<PositionSyncService>.Instance);
		services.Add(service);
		return service;
	}

	async Task<FirebaseAuthService> SignedUpAsync(TestAccount account)
	{
		FirebaseAuthService service = CreateAuthService();
		await service.InitializeAsync();
		FirebaseAuthResult result = await service.SignUpAsync(account.Email, password);
		Assert.True(result.Succeeded, result.ErrorMessage);
		return service;
	}

	static string NewContentHash() => Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());

	/// <summary>Pushes a position the way the reader does: scheduled, then flushed when the reader closes.</summary>
	static async Task PushAsync(PositionSyncService sync, string contentHash, string resourceHref, int charOffset, DateTimeOffset updatedAt)
	{
		Task scheduled = sync.SchedulePush(contentHash, resourceHref, charOffset, page: 2, pageCount: 9, updatedAt);
		await sync.FlushPendingPushAsync();
		await scheduled;
	}

	static async Task<(string IdToken, string UserId)> SignInDirectlyAsync(string email)
	{
		using HttpResponseMessage response = await http.PostAsJsonAsync(
			$"{identityToolkitUrl}:signInWithPassword?key={Uri.EscapeDataString(FirebaseOptions.WebApiKey)}",
			new Dictionary<string, object> { ["email"] = email, ["password"] = password, ["returnSecureToken"] = true });
		using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		Assert.True(response.IsSuccessStatusCode, json.RootElement.ToString());
		return (json.RootElement.GetProperty("idToken").GetString()!, json.RootElement.GetProperty("localId").GetString()!);
	}

	static string PositionUrl(string userId, string contentHash, string? idToken) =>
		$"{FirebaseOptions.DatabaseUrl}/users/{userId}/positions/{contentHash}.json" + (idToken is null ? string.Empty : $"?auth={idToken}");

	static async Task<HttpStatusCode> GetPositionStatusAsync(string? idToken, string userId, string contentHash)
	{
		using HttpResponseMessage response = await http.GetAsync(PositionUrl(userId, contentHash, idToken));
		return response.StatusCode;
	}

	/// <summary>Counts the requests a client sends, to tell a stream that stayed open from one that reconnected.</summary>
	sealed class CountingHandler() : DelegatingHandler(new HttpClientHandler())
	{
		int count;

		public int Count => count;

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Interlocked.Increment(ref count);
			return base.SendAsync(request, cancellationToken);
		}
	}

	/// <summary>Deletes the account's positions, then the account. A failure fails the test: it would leave the account behind.</summary>
	static async Task DeleteAccountAsync(TestAccount account)
	{
		using HttpResponseMessage signIn = await http.PostAsJsonAsync(
			$"{identityToolkitUrl}:signInWithPassword?key={Uri.EscapeDataString(FirebaseOptions.WebApiKey)}",
			new Dictionary<string, object> { ["email"] = account.Email, ["password"] = password, ["returnSecureToken"] = true });
		if (!signIn.IsSuccessStatusCode)
		{
			// The test failed before the account was created.
			return;
		}

		using JsonDocument json = JsonDocument.Parse(await signIn.Content.ReadAsStringAsync());
		string idToken = json.RootElement.GetProperty("idToken").GetString()!;
		string userId = json.RootElement.GetProperty("localId").GetString()!;

		foreach (string contentHash in account.ContentHashes)
		{
			using HttpResponseMessage deleted = await http.DeleteAsync(PositionUrl(userId, contentHash, idToken));
			Assert.True(deleted.IsSuccessStatusCode, $"Could not delete the test position {contentHash}: {deleted.StatusCode}");
		}

		using HttpResponseMessage deleteAccount = await http.PostAsJsonAsync(
			$"{identityToolkitUrl}:delete?key={Uri.EscapeDataString(FirebaseOptions.WebApiKey)}",
			new Dictionary<string, string> { ["idToken"] = idToken });
		Assert.True(deleteAccount.IsSuccessStatusCode, $"Could not delete the test account {account.Email}: {deleteAccount.StatusCode}");
	}

	[FirebaseLiveFact]
	public async Task SignUp_SignOut_SignIn_WorkAgainstFirebase()
	{
		TestAccount account = NewAccount();

		FirebaseAuthService service = await SignedUpAsync(account);
		Assert.True(service.IsSignedIn);
		Assert.Equal(account.Email, service.CurrentEmail);
		string userId = Assert.IsType<string>(service.CurrentUserId);
		Assert.False(string.IsNullOrEmpty(await service.TryGetValidIdTokenAsync()));
		AccountSecurityState? security = await service.RefreshSecurityStateAsync();
		Assert.Equal(new AccountSecurityState(false, null, null), security);

		await service.SignOutAsync();
		Assert.False(service.IsSignedIn);
		Assert.Null(await service.TryGetValidIdTokenAsync());

		FirebaseAuthResult result = await service.SignInAsync(account.Email, password);
		Assert.True(result.Succeeded, result.ErrorMessage);
		Assert.Equal((true, account.Email, userId), (service.IsSignedIn, service.CurrentEmail, service.CurrentUserId));
	}

	[FirebaseLiveFact]
	public async Task SignIn_WithTheWrongPassword_IsRefused()
	{
		TestAccount account = NewAccount();
		FirebaseAuthService service = await SignedUpAsync(account);
		await service.SignOutAsync();

		FirebaseAuthResult result = await service.SignInAsync(account.Email, password + "-wrong");

		Assert.Equal(FirebaseAuthResult.Failure("Incorrect email or password."), result);
		Assert.False(service.IsSignedIn);
	}

	[FirebaseLiveFact]
	public async Task SignUp_WithAnEmailThatHasAnAccount_IsRefused()
	{
		TestAccount account = NewAccount();
		// Signed out, so the second service doesn't restore this session from secure storage.
		await (await SignedUpAsync(account)).SignOutAsync();

		FirebaseAuthService second = CreateAuthService();
		await second.InitializeAsync();
		FirebaseAuthResult result = await second.SignUpAsync(account.Email, password);

		Assert.Equal(FirebaseAuthResult.Failure("An account with that email already exists."), result);
		Assert.False(second.IsSignedIn);
	}

	[FirebaseLiveFact(needsKeychain: true)]
	public async Task Session_AfterARestart_RefreshesItsTokenFromFirebase()
	{
		TestAccount account = NewAccount();
		string userId = (await SignedUpAsync(account)).CurrentUserId!;

		// A new service has no token in memory, only the stored refresh token, so this exchanges it with Firebase.
		FirebaseAuthService restarted = CreateAuthService();
		await restarted.InitializeAsync();
		string? idToken = await restarted.TryGetValidIdTokenAsync();

		Assert.True(restarted.IsSignedIn);
		Assert.False(string.IsNullOrEmpty(idToken));
		using HttpResponseMessage lookup = await http.PostAsJsonAsync(
			$"{identityToolkitUrl}:lookup?key={Uri.EscapeDataString(FirebaseOptions.WebApiKey)}",
			new Dictionary<string, string> { ["idToken"] = idToken! });
		using JsonDocument json = JsonDocument.Parse(await lookup.Content.ReadAsStringAsync());
		Assert.True(lookup.IsSuccessStatusCode, json.RootElement.ToString());
		Assert.Equal(userId, json.RootElement.GetProperty("users")[0].GetProperty("localId").GetString());
	}

	[FirebaseLiveFact]
	public async Task ReadingPosition_PushedOnOneDevice_IsPulledOnAnother()
	{
		TestAccount account = NewAccount();
		string contentHash = NewContentHash();
		account.ContentHashes.Add(contentHash);
		DateTimeOffset updatedAt = DateTimeOffset.UtcNow;
		await PushAsync(CreateSyncService(await SignedUpAsync(account)), contentHash, "OEBPS/Text/ch2.xhtml", 1234, updatedAt);

		// Another device: its own sign-in, its own sync service.
		FirebaseAuthService otherDevice = CreateAuthService();
		await otherDevice.InitializeAsync();
		Assert.True((await otherDevice.SignInAsync(account.Email, password)).Succeeded);
		RemoteReadingPosition? pulled = await CreateSyncService(otherDevice).TryPullPositionAsync(contentHash);

		Assert.NotNull(pulled);
		Assert.Equal(("OEBPS/Text/ch2.xhtml", 1234, 2, 9), (pulled.ResourceHref, pulled.CharOffset, pulled.Page, pulled.PageCount));
		Assert.InRange(pulled.UpdatedAt, updatedAt.AddSeconds(-1), updatedAt.AddSeconds(1));
	}

	[FirebaseLiveFact]
	public async Task ReadingPositions_AreReadableOnlyByTheirOwner()
	{
		TestAccount owner = NewAccount();
		string contentHash = NewContentHash();
		owner.ContentHashes.Add(contentHash);
		FirebaseAuthService ownerAuth = await SignedUpAsync(owner);
		string ownerId = ownerAuth.CurrentUserId!;
		await PushAsync(CreateSyncService(ownerAuth), contentHash, "OEBPS/Text/ch1.xhtml", 10, DateTimeOffset.UtcNow);

		TestAccount other = NewAccount();
		FirebaseAuthService otherAuth = await SignedUpAsync(other);
		(string otherToken, _) = await SignInDirectlyAsync(other.Email);
		(string ownerToken, _) = await SignInDirectlyAsync(owner.Email);

		Assert.Equal(HttpStatusCode.OK, await GetPositionStatusAsync(ownerToken, ownerId, contentHash));
		Assert.Equal(HttpStatusCode.Unauthorized, await GetPositionStatusAsync(otherToken, ownerId, contentHash));
		Assert.Equal(HttpStatusCode.Unauthorized, await GetPositionStatusAsync(idToken: null, ownerId, contentHash));
		// The other user's own copy of the book has no position: positions aren't shared by content hash alone.
		Assert.Null(await CreateSyncService(otherAuth).TryPullPositionAsync(contentHash));
	}

	[FirebaseLiveFact]
	public async Task ReadingPosition_PushedOnOneDevice_ReachesAnotherThatIsWatching()
	{
		TestAccount account = NewAccount();
		string contentHash = NewContentHash();
		account.ContentHashes.Add(contentHash);
		PositionSyncService firstDevice = CreateSyncService(await SignedUpAsync(account));

		// The other device watches with a client whose timeout is shorter than the wait below, as the app's sync client
		// has one (20 seconds): the stream has to outlive it rather than be cut off and reconnect.
		FirebaseAuthService otherAuth = CreateAuthService();
		await otherAuth.InitializeAsync();
		Assert.True((await otherAuth.SignInAsync(account.Email, password)).Succeeded);
		CountingHandler counting = new();
		using HttpClient shortTimeout = new(counting) { Timeout = TimeSpan.FromSeconds(5) };
		using PositionSyncService otherDevice = new(shortTimeout, otherAuth, NullLogger<PositionSyncService>.Instance);
		TaskCompletionSource<RemoteReadingPosition> received = new(TaskCreationOptions.RunContinuationsAsynchronously);

		using (otherDevice.WatchPosition(contentHash, position =>
		{
			received.TrySetResult(position);
			return Task.CompletedTask;
		}))
		{
			await Task.Delay(TimeSpan.FromSeconds(8));
			DateTimeOffset updatedAt = DateTimeOffset.UtcNow;
			await PushAsync(firstDevice, contentHash, "OEBPS/Text/ch3.xhtml", 77, updatedAt);

			RemoteReadingPosition position = await received.Task.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.Equal(("OEBPS/Text/ch3.xhtml", 77, 2, 9), (position.ResourceHref, position.CharOffset, position.Page, position.PageCount));
			Assert.InRange(position.UpdatedAt, updatedAt.AddSeconds(-1), updatedAt.AddSeconds(1));
			Assert.Equal(1, counting.Count);
		}
	}
}
