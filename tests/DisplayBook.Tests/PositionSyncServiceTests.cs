using System.Net;
using System.Text.Json;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Services;
using DisplayBook.App.Services.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DisplayBook.Tests;

public class PositionSyncServiceTests
{
	const string contentHash = "abc123";
	const string positionUrl = "https://displaybook-sync-default-rtdb.firebaseio.com/users/user-1/positions/abc123.json?auth=id-token";

	sealed class FakeAuthService : IFirebaseAuthService
	{
		public bool IsSignedIn { get; set; } = true;
		public string? CurrentEmail { get; set; } = "reader@example.com";
		public string? CurrentUserId { get; set; } = "user-1";
		public string? IdToken { get; set; } = "id-token";

		/// <summary>Tokens to hand out first, one per call, before falling back to <see cref="IdToken"/>.</summary>
		public Queue<string> NextIdTokens { get; } = [];

		public event EventHandler? AuthStateChanged
		{
			add { }
			remove { }
		}

		public Task<string?> TryGetValidIdTokenAsync(CancellationToken cancellationToken = default) =>
			Task.FromResult(NextIdTokens.TryDequeue(out string? next) ? next : IdToken);

		public Task InitializeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<FirebaseAuthResult> SignUpAsync(string email, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<FirebaseAuthResult> SignInAsync(string email, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<FirebaseAuthResult> CompleteMfaSignInAsync(MfaChallenge challenge, string code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task SignOutAsync() => throw new NotSupportedException();
		public Task<AccountSecurityState?> RefreshSecurityStateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<FirebaseAuthResult> SendEmailVerificationAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<TotpEnrollmentStart?> StartTotpEnrollmentAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<FirebaseAuthResult> FinalizeTotpEnrollmentAsync(string sessionInfo, string code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<FirebaseAuthResult> RemoveTotpEnrollmentAsync(string enrollmentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
	}

	sealed record RecordedRequest(HttpMethod Method, string? Url, string? Accept, string? Body);

	sealed class RecordingHandler(Func<HttpResponseMessage>? respond = null) : HttpMessageHandler
	{
		readonly Lock gate = new();
		readonly List<RecordedRequest> requests = [];

		public List<RecordedRequest> Requests
		{
			get
			{
				lock (gate)
				{
					return [.. requests];
				}
			}
		}

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
			lock (gate)
			{
				requests.Add(new RecordedRequest(request.Method, request.RequestUri?.AbsoluteUri, request.Headers.Accept.ToString(), body));
			}

			return respond?.Invoke() ?? new HttpResponseMessage(HttpStatusCode.OK);
		}
	}

	static HttpResponseMessage Json(HttpStatusCode status, string body) =>
		new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

	/// <summary>A Realtime Database event stream that sends <paramref name="events"/> and then ends.</summary>
	static HttpResponseMessage EventStream(params (string Event, string Data)[] events) =>
		new(HttpStatusCode.OK)
		{
			Content = new StringContent(
				string.Concat(events.Select(e => $"event: {e.Event}\ndata: {e.Data}\n\n")),
				System.Text.Encoding.UTF8,
				"text/event-stream")
		};

	/// <summary>Collects what a watch reports, and waits for a given number of reports.</summary>
	sealed class Reports
	{
		readonly Lock gate = new();
		readonly List<RemoteReadingPosition> positions = [];

		public Task OnChanged(RemoteReadingPosition position)
		{
			lock (gate)
			{
				positions.Add(position);
			}

			return Task.CompletedTask;
		}

		public async Task<List<RemoteReadingPosition>> WaitForAsync(int count)
		{
			DateTime deadline = DateTime.UtcNow.AddSeconds(15);
			while (DateTime.UtcNow < deadline)
			{
				lock (gate)
				{
					if (positions.Count >= count)
					{
						return positions[..count];
					}
				}

				await Task.Delay(20);
			}

			throw new TimeoutException($"Expected {count} reports.");
		}
	}

	static long Milliseconds(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

	static PositionSyncService CreateService(RecordingHandler handler, FakeAuthService auth) =>
		new(new HttpClient(handler), auth, NullLogger<PositionSyncService>.Instance);

	static readonly DateTimeOffset updatedAt = new(2026, 10, 14, 9, 30, 0, TimeSpan.Zero);

	[Fact]
	public async Task FlushPendingPush_PutsThePositionAtTheUsersNode()
	{
		RecordingHandler handler = new();
		FakeAuthService auth = new();
		using PositionSyncService service = CreateService(handler, auth);

		Task scheduled = service.SchedulePush(contentHash, "Text/ch1.xhtml", 1234, 5, 20, updatedAt);
		await service.FlushPendingPushAsync();
		await scheduled;

		RecordedRequest request = Assert.Single(handler.Requests);
		Assert.Equal(HttpMethod.Put, request.Method);
		Assert.Equal(positionUrl, request.Url);

		// Exactly the fields database.rules.json allows, with the types it requires.
		using JsonDocument body = JsonDocument.Parse(request.Body!);
		Assert.Equal(
			["resourceHref", "charOffset", "page", "pageCount", "updatedAt"],
			body.RootElement.EnumerateObject().Select(property => property.Name));
		Assert.Equal("Text/ch1.xhtml", body.RootElement.GetProperty("resourceHref").GetString());
		Assert.Equal(1234, body.RootElement.GetProperty("charOffset").GetInt32());
		Assert.Equal(5, body.RootElement.GetProperty("page").GetInt32());
		Assert.Equal(20, body.RootElement.GetProperty("pageCount").GetInt32());
		Assert.Equal(Milliseconds(updatedAt), body.RootElement.GetProperty("updatedAt").GetInt64());
	}

	[Fact]
	public async Task SchedulePush_SupersededByNewerPosition_OnlyNewestIsSent()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		Task first = service.SchedulePush(contentHash, "Text/ch1.xhtml", 10, 1, 20, updatedAt);
		Task second = service.SchedulePush(contentHash, "Text/ch2.xhtml", 99, 2, 20, updatedAt.AddMinutes(1));
		await service.FlushPendingPushAsync();
		await Task.WhenAll(first, second);

		RecordedRequest request = Assert.Single(handler.Requests);
		Assert.Contains("Text/ch2.xhtml", request.Body);
		Assert.DoesNotContain("Text/ch1.xhtml", request.Body);
	}

	// A position the user moved to, still waiting to go, is dropped when one they didn't (another device's, accepted)
	// supersedes it: sent afterwards it would overwrite that one.
	[Fact]
	public async Task CancelPendingPush_DropsTheWaitingPositionUnsent()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		Task scheduled = service.SchedulePush(contentHash, "Text/ch1.xhtml", 10, 1, 20, updatedAt);
		service.CancelPendingPush();
		await scheduled;
		await service.FlushPendingPushAsync();

		Assert.Empty(handler.Requests);

		// Nothing stays cancelled: the next position is pushed as usual.
		Task next = service.SchedulePush(contentHash, "Text/ch2.xhtml", 20, 2, 20, updatedAt.AddMinutes(1));
		await service.FlushPendingPushAsync();
		await next;
		Assert.Contains("Text/ch2.xhtml", Assert.Single(handler.Requests).Body);
	}

	[Fact]
	public async Task FlushPendingPush_NothingScheduled_SendsNothing()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		await service.FlushPendingPushAsync();

		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task FlushPendingPush_Twice_SendsOnlyOnce()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		Task scheduled = service.SchedulePush(contentHash, "Text/ch1.xhtml", 0, 0, 1, updatedAt);
		await service.FlushPendingPushAsync();
		await service.FlushPendingPushAsync();
		await scheduled;

		Assert.Single(handler.Requests);
	}

	[Fact]
	public async Task SchedulePush_SignedOut_SendsNothing()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService { IsSignedIn = false });

		await service.SchedulePush(contentHash, "Text/ch1.xhtml", 0, 0, 1, updatedAt);
		await service.FlushPendingPushAsync();

		Assert.Empty(handler.Requests);
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	public async Task SchedulePush_BlankContentHash_SendsNothing(string blankHash)
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		await service.SchedulePush(blankHash, "Text/ch1.xhtml", 0, 0, 1, updatedAt);
		await service.FlushPendingPushAsync();

		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task FlushPendingPush_NoValidToken_SendsNothing()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService { IdToken = null });

		Task scheduled = service.SchedulePush(contentHash, "Text/ch1.xhtml", 0, 0, 1, updatedAt);
		await service.FlushPendingPushAsync();
		await scheduled;

		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task FlushPendingPush_ServerErrorOrException_DoesNotThrow()
	{
		RecordingHandler failing = new(() => throw new HttpRequestException("offline"));
		using PositionSyncService service = CreateService(failing, new FakeAuthService());

		Task scheduled = service.SchedulePush(contentHash, "Text/ch1.xhtml", 0, 0, 1, updatedAt);
		await service.FlushPendingPushAsync();
		await scheduled;

		Assert.Single(failing.Requests);
	}

	[Fact]
	public async Task TryPullPosition_ParsesThePosition()
	{
		RecordingHandler handler = new(() => Json(HttpStatusCode.OK, $$"""
			{ "resourceHref": "Text/ch3.xhtml", "charOffset": 4321, "page": 7, "pageCount": 30, "updatedAt": {{Milliseconds(updatedAt)}} }
			"""));
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		RemoteReadingPosition? position = await service.TryPullPositionAsync(contentHash);

		Assert.Equal(new RemoteReadingPosition("Text/ch3.xhtml", 4321, 7, 30, updatedAt), position);
		RecordedRequest request = Assert.Single(handler.Requests);
		Assert.Equal(HttpMethod.Get, request.Method);
		Assert.Equal(positionUrl, request.Url);
	}

	[Fact]
	public async Task TryPullPosition_MissingOptionalFields_UsesDefaults()
	{
		RecordingHandler handler = new(() => Json(HttpStatusCode.OK, """
			{ "resourceHref": "Text/ch1.xhtml" }
			"""));
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		RemoteReadingPosition? position = await service.TryPullPositionAsync(contentHash);

		Assert.Equal(new RemoteReadingPosition("Text/ch1.xhtml", -1, 0, 1, DateTimeOffset.MinValue), position);
	}

	[Theory]
	[InlineData("null")]
	[InlineData("""{ "page": 3 }""")]
	[InlineData("""{ "resourceHref": 12 }""")]
	[InlineData("[]")]
	[InlineData("not json")]
	public async Task TryPullPosition_UnusableDocument_ReturnsNull(string body)
	{
		RecordingHandler handler = new(() => Json(HttpStatusCode.OK, body));
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		Assert.Null(await service.TryPullPositionAsync(contentHash));
	}

	[Theory]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.Forbidden)]
	[InlineData(HttpStatusCode.InternalServerError)]
	public async Task TryPullPosition_NonSuccessStatus_ReturnsNull(HttpStatusCode status)
	{
		RecordingHandler handler = new(() => new HttpResponseMessage(status));
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		Assert.Null(await service.TryPullPositionAsync(contentHash));
	}

	[Fact]
	public async Task TryPullPosition_NoValidToken_ReturnsNullWithoutRequest()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService { IdToken = null });

		Assert.Null(await service.TryPullPositionAsync(contentHash));
		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task TryPullPosition_NoUserId_ReturnsNullWithoutRequest()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService { CurrentUserId = null });

		Assert.Null(await service.TryPullPositionAsync(contentHash));
		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task TryPullPosition_BlankContentHash_ReturnsNullWithoutRequest()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService());

		Assert.Null(await service.TryPullPositionAsync("  "));
		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task TryPullPosition_EscapesUserIdAndContentHashInUrl()
	{
		RecordingHandler handler = new(() => new HttpResponseMessage(HttpStatusCode.NotFound));
		using PositionSyncService service = CreateService(handler, new FakeAuthService { CurrentUserId = "user/1" });

		await service.TryPullPositionAsync("hash with space");

		RecordedRequest request = Assert.Single(handler.Requests);
		Assert.EndsWith("/users/user%2F1/positions/hash%20with%20space.json?auth=id-token", request.Url);
	}

	[Fact]
	public async Task WatchPosition_ReportsTheCurrentPositionAndEachChange()
	{
		DateTimeOffset later = updatedAt.AddMinutes(5);
		RecordingHandler handler = new(() => EventStream(
			("put", $$$"""{"path":"/","data":{"resourceHref":"Text/ch1.xhtml","charOffset":5,"page":1,"pageCount":10,"updatedAt":{{{Milliseconds(updatedAt)}}}}}"""),
			("keep-alive", "null"),
			("patch", $$$"""{"path":"/","data":{"charOffset":99,"updatedAt":{{{Milliseconds(later)}}}}}"""),
			("put", """{"path":"/resourceHref","data":"Text/ch2.xhtml"}""")));
		using PositionSyncService service = CreateService(handler, new FakeAuthService());
		Reports reports = new();

		using (service.WatchPosition(contentHash, reports.OnChanged))
		{
			Assert.Equal(
				[
					new RemoteReadingPosition("Text/ch1.xhtml", 5, 1, 10, updatedAt),
					new RemoteReadingPosition("Text/ch1.xhtml", 99, 1, 10, later),
					new RemoteReadingPosition("Text/ch2.xhtml", 99, 1, 10, later),
				],
				await reports.WaitForAsync(3));
		}

		RecordedRequest request = handler.Requests[0];
		Assert.Equal((HttpMethod.Get, positionUrl, "text/event-stream"), (request.Method, request.Url, request.Accept));
	}

	[Fact]
	public async Task WatchPosition_NoPositionYet_ReportsOnlyOnceOneIsSaved()
	{
		RecordingHandler handler = new(() => EventStream(
			("put", """{"path":"/","data":null}"""),
			("put", $$$"""{"path":"/","data":{"resourceHref":"Text/ch4.xhtml","charOffset":0,"page":0,"pageCount":3,"updatedAt":{{{Milliseconds(updatedAt)}}}}}""")));
		using PositionSyncService service = CreateService(handler, new FakeAuthService());
		Reports reports = new();

		using (service.WatchPosition(contentHash, reports.OnChanged))
		{
			Assert.Equal([new RemoteReadingPosition("Text/ch4.xhtml", 0, 0, 3, updatedAt)], await reports.WaitForAsync(1));
		}
	}

	[Fact]
	public async Task WatchPosition_WhenTheTokenExpires_ReconnectsWithANewOne()
	{
		int connections = 0;
		RecordingHandler handler = new(() => Interlocked.Increment(ref connections) == 1
			? EventStream(("auth_revoked", "\"credential is no longer valid\""))
			: EventStream(("put", $$$"""{"path":"/","data":{"resourceHref":"Text/ch2.xhtml","charOffset":7,"page":0,"pageCount":1,"updatedAt":{{{Milliseconds(updatedAt)}}}}}""")));
		FakeAuthService auth = new();
		auth.NextIdTokens.Enqueue("expiring-token");
		using PositionSyncService service = CreateService(handler, auth);
		Reports reports = new();

		using (service.WatchPosition(contentHash, reports.OnChanged))
		{
			Assert.Equal([new RemoteReadingPosition("Text/ch2.xhtml", 7, 0, 1, updatedAt)], await reports.WaitForAsync(1));
		}

		List<RecordedRequest> requests = handler.Requests;
		Assert.EndsWith("?auth=expiring-token", requests[0].Url);
		Assert.EndsWith("?auth=id-token", requests[1].Url);
	}

	[Fact]
	public void WatchPosition_SignedOut_DoesNotConnect()
	{
		RecordingHandler handler = new();
		using PositionSyncService service = CreateService(handler, new FakeAuthService { IsSignedIn = false });

		using (service.WatchPosition(contentHash, _ => Task.CompletedTask))
		{
			Assert.Empty(handler.Requests);
		}
	}
}
