using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DisplayBook.App.Interfaces;
using Microsoft.Extensions.Logging;

namespace DisplayBook.App.Services.Sync;

/// <summary>
/// Syncs reading positions through the Firebase Realtime Database's REST API. Each position is one node,
/// <c>users/{uid}/positions/{contentHash}</c>, which database.rules.json lets only that user read or write;
/// requests authenticate with the user's ID token (<c>?auth=</c>). Pushes are debounced PUTs, pulls are GETs,
/// and <see cref="WatchPosition"/> keeps a streaming GET open (server-sent events), which is how a position saved
/// on one device reaches another that has the book open.
/// </summary>
public sealed partial class PositionSyncService(HttpClient httpClient, IFirebaseAuthService authService, ILogger<PositionSyncService> logger) : IPositionSyncService, IDisposable
{
	static readonly TimeSpan debounceDelay = TimeSpan.FromSeconds(4);

	// How long a watch waits before reconnecting: the first delay after a connection that worked, doubled after
	// each one that didn't (offline, server error), up to the longest.
	static readonly TimeSpan firstReconnectDelay = TimeSpan.FromSeconds(2);
	static readonly TimeSpan longestReconnectDelay = TimeSpan.FromMinutes(1);

	readonly Lock pendingLock = new();
	PendingPush? pending;
	CancellationTokenSource? debounceCts;
	bool disposedValue;

	public async Task SchedulePush(string contentHash, string resourceHref, int charOffset, int page, int pageCount, DateTimeOffset updatedAtUtc)
	{
		if (!authService.IsSignedIn || string.IsNullOrWhiteSpace(contentHash))
		{
			return;
		}

		CancellationTokenSource cts;
		CancellationTokenSource? previousCts;
		lock (pendingLock)
		{
			pending = new PendingPush(contentHash, resourceHref, charOffset, page, pageCount, updatedAtUtc);
			previousCts = debounceCts;
			debounceCts = new CancellationTokenSource();
			cts = debounceCts;
		}
		// These sources are deliberately not disposed. Nothing here calls CancelAfter or reads
		// CancellationToken.WaitHandle, so a source holds no timer or wait handle to release and
		// costs nothing to leave to the GC. Disposing one is actively unsafe: cts.Token below is
		// read outside the lock, so a superseding schedule can cancel and dispose that same
		// source in between, and CancellationTokenSource.Token throws ObjectDisposedException
		// once disposed -- which escapes the TaskCanceledException catch in RunDebouncedPushAsync
		// and surfaces as an unobserved exception, since callers discard this task.
		if (previousCts is not null)
		{
			await previousCts.CancelAsync();
		}

		await RunDebouncedPushAsync(cts.Token);
	}

	async Task RunDebouncedPushAsync(CancellationToken cancellationToken)
	{
		try
		{
			await Task.Delay(debounceDelay, cancellationToken);
		}
		catch (TaskCanceledException)
		{
			return;
		}

		await PushPendingAsync(cancellationToken);
	}

	public async Task FlushPendingPushAsync()
	{
		CancellationTokenSource? pendingCts;
		lock (pendingLock)
		{
			pendingCts = debounceCts;
			debounceCts = null;
		}

		if (pendingCts is not null)
		{
			await pendingCts.CancelAsync();
		}

		await PushPendingAsync(CancellationToken.None);
	}

	public void CancelPendingPush()
	{
		CancellationTokenSource? pendingCts;
		lock (pendingLock)
		{
			pending = null;
			pendingCts = debounceCts;
			debounceCts = null;
		}

		// Not disposed, for the reason SchedulePush gives.
		pendingCts?.Cancel();
	}

	async Task PushPendingAsync(CancellationToken cancellationToken)
	{
		PendingPush? pending1;
		lock (pendingLock)
		{
			pending1 = this.pending;
			this.pending = null;
		}

		if (pending1 is null)
		{
			return;
		}

		try
		{
			string? idToken = await authService.TryGetValidIdTokenAsync(cancellationToken);
			if (idToken is null || authService.CurrentUserId is not { } uid)
			{
				return;
			}

			RealtimePosition position = new(
				pending1.ResourceHref,
				pending1.CharOffset,
				pending1.Page,
				pending1.PageCount,
				pending1.UpdatedAtUtc.ToUnixTimeMilliseconds());
			using HttpRequestMessage request = new(HttpMethod.Put, BuildPositionUrl(uid, pending1.ContentHash, idToken));
			request.Content = JsonContent.Create(position, SyncJsonContext.Default.RealtimePosition);

			using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
			if (!response.IsSuccessStatusCode)
			{
				logger.LogWarning("Could not push reading position ({Status}) for content hash {ContentHash}.", response.StatusCode, pending1.ContentHash);
			}
		}
		catch (OperationCanceledException)
		{
			// A newer position superseded this push while it was in flight. SchedulePush assigns
			// the newer pending value before cancelling this token, so that push carries the
			// newer locator -- nothing to log, and nothing to retry. Caught rather than left to
			// propagate because callers fire this and discard the task (ReaderViewModel), which
			// would otherwise turn a routine page turn into an unobserved task exception.
		}
		catch (Exception exception)
		{
			logger.LogWarning(exception, "Could not push reading position for content hash {ContentHash}.", pending1.ContentHash);
		}
	}

	public async Task<RemoteReadingPosition?> TryPullPositionAsync(string contentHash, CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(contentHash))
		{
			return null;
		}

		string? idToken = await authService.TryGetValidIdTokenAsync(cancellationToken);
		if (idToken is null)
		{
			return null;
		}

		if (authService.CurrentUserId is not { } uid)
		{
			return null;
		}

		try
		{
			using HttpRequestMessage request = new(HttpMethod.Get, BuildPositionUrl(uid, contentHash, idToken));
			using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
			if (!response.IsSuccessStatusCode)
			{
				logger.LogWarning("Could not pull reading position ({Status}) for content hash {ContentHash}.", response.StatusCode, contentHash);
				return null;
			}

			// A position that was never saved reads back as JSON null.
			using JsonDocument json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
			return json.RootElement.ValueKind == JsonValueKind.Object
				? ParsePosition(json.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone()))
				: null;
		}
		catch (Exception exception)
		{
			logger.LogWarning(exception, "Could not pull reading position for content hash {ContentHash}.", contentHash);
			return null;
		}
	}

	public IDisposable WatchPosition(string contentHash, Func<RemoteReadingPosition, Task> onChanged)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
		ArgumentNullException.ThrowIfNull(onChanged);

		// WatchAsync owns the source and disposes it when it ends; disposing the watch only cancels it.
		CancellationTokenSource watchCts = new();
		_ = WatchAsync(contentHash, onChanged, watchCts);
		return new PositionWatch(watchCts);
	}

	/// <summary>
	/// Keeps a stream open for the position until the watch is cancelled or the user signs out, reconnecting after
	/// the server ends one (it does when the ID token expires, after an hour) or the connection fails. Never throws:
	/// nothing awaits it.
	/// </summary>
	async Task WatchAsync(string contentHash, Func<RemoteReadingPosition, Task> onChanged, CancellationTokenSource watchCts)
	{
		CancellationToken cancellationToken = watchCts.Token;
		TimeSpan nextDelay = firstReconnectDelay;
		try
		{
			while (authService.IsSignedIn)
			{
				string? idToken = await authService.TryGetValidIdTokenAsync(cancellationToken);
				bool connected = false;
				if (idToken is not null && authService.CurrentUserId is { } uid)
				{
					try
					{
						connected = await ListenAsync(BuildPositionUrl(uid, contentHash, idToken), contentHash, onChanged, cancellationToken);
					}
					catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
					{
						logger.LogWarning(exception, "The reading-position stream for content hash {ContentHash} failed.", contentHash);
					}
				}

				TimeSpan delay = connected ? firstReconnectDelay : nextDelay;
				nextDelay = connected ? firstReconnectDelay : TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, longestReconnectDelay.Ticks));
				await Task.Delay(delay, cancellationToken);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// The watch was disposed.
		}
		catch (Exception exception)
		{
			logger.LogWarning(exception, "Stopped watching the reading position for content hash {ContentHash}.", contentHash);
		}
		finally
		{
			watchCts.Dispose();
		}
	}

	/// <summary>
	/// Reads one server-sent-event stream (the Realtime Database's REST streaming protocol) until the server ends it
	/// or the watch is cancelled, reporting the position after each change. Returns whether the stream connected.
	/// </summary>
	async Task<bool> ListenAsync(string url, string contentHash, Func<RemoteReadingPosition, Task> onChanged, CancellationToken cancellationToken)
	{
		using HttpRequestMessage request = new(HttpMethod.Get, url);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

		// Only the headers are awaited, so the client's timeout doesn't cut the stream off.
		using HttpResponseMessage response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
		if (!response.IsSuccessStatusCode)
		{
			logger.LogWarning("Could not watch reading position ({Status}) for content hash {ContentHash}.", response.StatusCode, contentHash);
			return false;
		}

		await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
		using StreamReader reader = new(stream);
		Dictionary<string, JsonElement> fields = [];
		string? eventName = null;
		string? data = null;
		while (await reader.ReadLineAsync(cancellationToken) is { } line)
		{
			if (line.StartsWith("event:", StringComparison.Ordinal))
			{
				eventName = line["event:".Length..].Trim();
			}
			else if (line.StartsWith("data:", StringComparison.Ordinal))
			{
				data = line["data:".Length..].Trim();
			}
			else if (line.Length == 0 && eventName is not null)
			{
				if (!await HandleEventAsync(eventName, data, fields, onChanged, contentHash))
				{
					return true;
				}

				eventName = null;
				data = null;
			}
		}

		return true;
	}

	/// <summary>
	/// Handles one event from the stream. Returns false when the server is ending the stream: <c>cancel</c> (the rules
	/// refused it) or <c>auth_revoked</c> (the ID token expired, so reconnect with a fresh one). <c>keep-alive</c> and
	/// anything unknown are ignored.
	/// </summary>
	async Task<bool> HandleEventAsync(string eventName, string? data, Dictionary<string, JsonElement> fields, Func<RemoteReadingPosition, Task> onChanged, string contentHash)
	{
		switch (eventName)
		{
			case "put" or "patch" when data is not null && ApplyChange(fields, data, replace: eventName == "put"):
				if (ParsePosition(fields) is { } position)
				{
					await ReportAsync(onChanged, position, contentHash);
				}

				return true;
			case "cancel":
				logger.LogWarning("The database refused to stream the reading position for content hash {ContentHash}: {Reason}.", contentHash, data);
				return false;
			case "auth_revoked":
				return false;
			default:
				return true;
		}
	}

	async Task ReportAsync(Func<RemoteReadingPosition, Task> onChanged, RemoteReadingPosition position, string contentHash)
	{
		try
		{
			await onChanged(position);
		}
		catch (Exception exception)
		{
			logger.LogWarning(exception, "Handling a synced reading position for content hash {ContentHash} failed.", contentHash);
		}
	}

	/// <summary>
	/// Applies a <c>put</c> or <c>patch</c> event (<c>{ "path": ..., "data": ... }</c>) to the watched position's
	/// fields. A put at <c>/</c> replaces the whole position (null deletes it); a put at <c>/field</c> sets one
	/// field; a patch merges its fields in. Returns false for an event that isn't one of those.
	/// </summary>
	static bool ApplyChange(Dictionary<string, JsonElement> fields, string data, bool replace)
	{
		using JsonDocument json = JsonDocument.Parse(data);
		if (!json.RootElement.TryGetProperty("path", out JsonElement pathElement) ||
			pathElement.GetString() is not { } path ||
			!json.RootElement.TryGetProperty("data", out JsonElement value))
		{
			return false;
		}

		string field = path.Trim('/');
		if (field.Length > 0)
		{
			if (!replace || field.Contains('/', StringComparison.Ordinal))
			{
				return false;
			}

			SetField(fields, field, value);
			return true;
		}

		if (replace)
		{
			fields.Clear();
		}

		if (value.ValueKind == JsonValueKind.Object)
		{
			foreach (JsonProperty property in value.EnumerateObject())
			{
				SetField(fields, property.Name, property.Value);
			}
		}

		return true;
	}

	static void SetField(Dictionary<string, JsonElement> fields, string name, JsonElement value)
	{
		if (value.ValueKind == JsonValueKind.Null)
		{
			fields.Remove(name);
		}
		else
		{
			fields[name] = value.Clone();
		}
	}

	static RemoteReadingPosition? ParsePosition(Dictionary<string, JsonElement> fields)
	{
		string? resourceHref = fields.TryGetValue("resourceHref", out JsonElement href) && href.ValueKind == JsonValueKind.String
			? href.GetString()
			: null;
		if (string.IsNullOrWhiteSpace(resourceHref))
		{
			return null;
		}

		DateTimeOffset updatedAt = GetLong(fields, "updatedAt") is { } milliseconds
			? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
			: DateTimeOffset.MinValue;
		return new RemoteReadingPosition(
			resourceHref,
			(int?)GetLong(fields, "charOffset") ?? -1,
			(int?)GetLong(fields, "page") ?? 0,
			(int?)GetLong(fields, "pageCount") ?? 1,
			updatedAt);
	}

	static long? GetLong(Dictionary<string, JsonElement> fields, string name) =>
		fields.TryGetValue(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number)
			? number
			: null;

	static string BuildPositionUrl(string uid, string contentHash, string idToken) =>
		$"{FirebaseOptions.DatabaseUrl}/users/{Uri.EscapeDataString(uid)}/positions/{Uri.EscapeDataString(contentHash)}.json?auth={Uri.EscapeDataString(idToken)}";

	sealed partial class PositionWatch(CancellationTokenSource watchCts) : IDisposable
	{
		int disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref disposed, 1) != 0)
			{
				return;
			}

			try
			{
				watchCts.Cancel();
			}
			catch (ObjectDisposedException)
			{
				// The watch had already stopped by itself (the user signed out) and disposed its source.
			}
		}
	}

	sealed record PendingPush(string ContentHash, string ResourceHref, int CharOffset, int Page, int PageCount, DateTimeOffset UpdatedAtUtc);

	void Dispose(bool disposing)
	{
		if (!disposedValue)
		{
			if (disposing)
			{
				debounceCts?.Dispose();
				debounceCts = null;
			}

			disposedValue = true;
		}
	}

	public void Dispose()
	{
		// Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}
}