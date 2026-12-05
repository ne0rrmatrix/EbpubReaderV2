namespace DisplayBook.App.Interfaces;

public sealed record RemoteReadingPosition(string ResourceHref, int CharOffset, int Page, int PageCount, DateTimeOffset UpdatedAt);

/// <summary>
/// Syncs reading position across devices via the Firebase Realtime Database's REST API, keyed by a
/// book's <c>ContentHash</c> (stable across devices for a byte-identical EPUB,
/// unlike the locally-generated book Id). No-ops entirely when signed out.
/// </summary>
public interface IPositionSyncService
{
	/// <summary>
	/// Queues a push of the given position, debounced so rapid page turns/scrolls
	/// (the reader reports a position on nearly every one) don't each trigger a
	/// network write. Call <see cref="FlushPendingPushAsync"/> to send immediately.
	/// </summary>
	Task SchedulePush(string contentHash, string resourceHref, int charOffset, int page, int pageCount, DateTimeOffset updatedAtUtc);

	/// <summary>Sends any pending debounced push immediately (e.g. when leaving the reader).</summary>
	Task FlushPendingPushAsync();

	/// <summary>
	/// Drops any pending debounced push without sending it: the position it carries has been superseded by one this
	/// device didn't move to itself (another device's, accepted), which mustn't be overwritten with it.
	/// </summary>
	void CancelPendingPush();

	Task<RemoteReadingPosition?> TryPullPositionAsync(string contentHash, CancellationToken cancellationToken = default);

	/// <summary>
	/// Watches the synced position for <paramref name="contentHash"/> until the returned object is disposed:
	/// <paramref name="onChanged"/> is called, on a background thread, with the position as it stands when the
	/// watch connects and again every time any device changes it, this one included. Reconnects by itself after a
	/// dropped connection or an expired token, and stops when the user signs out.
	/// </summary>
	IDisposable WatchPosition(string contentHash, Func<RemoteReadingPosition, Task> onChanged);
}
