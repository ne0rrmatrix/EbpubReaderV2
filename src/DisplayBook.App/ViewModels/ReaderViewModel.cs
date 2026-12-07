using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;
using DisplayBook.App.Services;
using DisplayBook.Viewer.Models;
using DisplayBook.Viewer.Services;
using Microsoft.Extensions.Logging;

namespace DisplayBook.App.ViewModels;

public partial class ReaderViewModel(
	IBookCatalogService catalogService,
	IPositionSyncService syncService,
	ILogger<ReaderViewModel> logger) : ObservableObject
{
	static readonly TimeSpan remotePositionLookupTimeout = TimeSpan.FromSeconds(3);
	const string refocusTrigger = "Refocus";
	const string liveTrigger = "Live update";

	/// <summary>
	/// The newest reading-position timestamp this device has already accounted for: its own
	/// last saved position, or a synced one the user has already been asked about. A synced
	/// position is only worth prompting about on refocus if it's newer than this -- otherwise
	/// it's either this device's own push echoing back, or one the user already declined.
	/// </summary>
	DateTimeOffset latestKnownPositionAt = DateTimeOffset.MinValue;

	/// <summary>
	/// Set while a synced position is being looked up or offered, so a refocus arriving during
	/// book open (whose own prompt is in flight) or during another refocus check can't stack a
	/// second prompt on top of the first.
	/// </summary>
	bool isResolvingRemotePosition;

	/// <summary>
	/// <see cref="latestKnownPositionAt"/> as it stood when the app last lost focus, which is what
	/// a refocus check compares against. Not the live value: coming back to the foreground
	/// re-lays the reader out (on Windows the click that refocuses the window also toggles the
	/// reader chrome, switching between one- and two-column layouts; on iOS unlocking re-applies
	/// the safe area), and the position re-sampled from that new layout is reported -- and
	/// stamped "now" -- while the remote lookup is still in flight, which would otherwise make
	/// every position synced from another device look older than this one's.
	/// </summary>
	DateTimeOffset? knownPositionAtDeactivation;

	/// <summary>
	/// The newest synced position seen for the open book, from the watch or a lookup. An offer on screen is answered
	/// for this one: the other device may save several more while the prompt waits (it's still being read), and those
	/// were each offered again in turn, one prompt per page turn there.
	/// </summary>
	RemoteReadingPosition? newestRemotePosition;

	/// <summary>The open book's synced position, watched while the reader is on screen (see <see cref="WatchRemotePosition"/>).</summary>
	IDisposable? remotePositionWatch;
	string? watchedContentHash;

	/// <summary>
	/// Raised on the UI thread when the user accepts a position another device synced while the book was open. The
	/// reader page moves the reader there.
	/// </summary>
	public event EventHandler<EpubLocator>? SyncedPositionAccepted;

	[ObservableProperty]
	public partial BookSummary? Book { get; set; }

	[ObservableProperty]
	public partial EpubLocator Locator { get; set; } = EpubLocator.Empty;

	[ObservableProperty]
	public partial EpubArchive? PublicationSource { get; set; }

	/// <summary>
	/// Loads the book by id, gets its persisted .epub ready to display -- read into memory,
	/// parsed, and assembled into its combined reading document, usually already done by the
	/// details page's prefetch -- and resolves its start locator, checking for a position
	/// synced from another device and, if it disagrees with this device's own position,
	/// prompting the user to choose which one to open at. <see cref="Locator"/>
	/// and <see cref="PublicationSource"/> are always set before <see cref="Book"/>: the
	/// EpubReaderView control only reads its bound StartLocator once, when it (re)loads a
	/// publication in response to Book/PublicationSource changing, so Book must never become
	/// non-empty until both the final locator (local, or remote if the user chose to jump to
	/// it) and the parsed publication are already in place. The remote lookup is bounded by a short timeout
	/// so a slow/unreachable network never delays opening a book for long -- and it runs
	/// concurrently with parsing the .epub rather than before it, since the two are independent
	/// and the remote lookup (auth token refresh + a Realtime Database round trip) can otherwise take far
	/// longer than reading the book off local disk.
	/// </summary>
	public async Task InitializeAsync(string bookId)
	{
		BookSummary? book = await catalogService.GetBookAsync(bookId);
		if (book is null)
		{
			return;
		}

		EpubLocator locator = string.IsNullOrWhiteSpace(book.LocatorResourceHref)
			? EpubLocator.Empty
			: new EpubLocator(book.LocatorResourceHref, book.LocatorPage, book.LocatorPageCount, book.LocatorCharOffset);

		latestKnownPositionAt = book.LastOpenedAt ?? DateTimeOffset.MinValue;
		newestRemotePosition = null;
		Task<EpubLocator> resolvedLocatorTask = ResolveRemoteLocatorAsync(book, locator);
		Task<EpubArchive> publicationSourceTask = EpubArchivePrefetchCache.TakeOrOpenAsync(book.Id, BookStorageService.GetAbsolutePath(book.EpubRelativePath));
		isResolvingRemotePosition = true;
		try
		{
			await Task.WhenAll(resolvedLocatorTask, publicationSourceTask);
		}
		finally
		{
			isResolvingRemotePosition = false;
		}

		Locator = resolvedLocatorTask.Result;
		PublicationSource = publicationSourceTask.Result;
		Book = book;
		Log.Opening(logger, book.Id, Locator.ResourceHref, Locator.Page, Locator.PageCount, Locator.CharOffset);
		WatchRemotePosition();
	}

	async Task<EpubLocator> ResolveRemoteLocatorAsync(BookSummary book, EpubLocator localLocator)
	{
		Log.LocalLocator(logger, book.ContentHash, localLocator.ResourceHref, localLocator.Page, localLocator.PageCount, localLocator.CharOffset, book.LastOpenedAt);

		if (string.IsNullOrEmpty(book.ContentHash))
		{
			Log.NoContentHash(logger, book.Id);
			return localLocator;
		}

		using CancellationTokenSource timeoutCts = new(remotePositionLookupTimeout);
		RemoteReadingPosition? remote;
		try
		{
			remote = await syncService.TryPullPositionAsync(book.ContentHash, timeoutCts.Token);
		}
		catch (OperationCanceledException exception)
		{
			Log.RemoteLookupTimedOut(logger, exception, book.ContentHash);
			return localLocator;
		}

		if (remote is null || string.IsNullOrWhiteSpace(remote.ResourceHref))
		{
			Log.NoRemotePosition(logger, book.ContentHash);
			return localLocator;
		}

		EpubLocator remoteLocator = new(remote.ResourceHref, remote.Page, remote.PageCount, remote.CharOffset);
		Log.RemoteLocator(logger, book.ContentHash, remoteLocator.ResourceHref, remoteLocator.Page, remoteLocator.PageCount, remoteLocator.CharOffset, remote.UpdatedAt);
		NoteSyncedPosition(remote.UpdatedAt);

		// Nothing to choose between if this device has never read the book, or the two
		// positions already agree -- only ask when accepting the remote position would
		// actually move the reader somewhere else.
		if (string.IsNullOrWhiteSpace(localLocator.ResourceHref) || IsSamePosition(localLocator, remoteLocator))
		{
			Log.AdoptingRemoteWithoutPrompt(logger, book.ContentHash);
			return remoteLocator;
		}

		DateTimeOffset localUpdatedAt = book.LastOpenedAt ?? DateTimeOffset.MinValue;
		bool remoteIsNewer = remote.UpdatedAt > localUpdatedAt;
		bool acceptRemote = await PromptToAdoptRemotePositionAsync(remoteIsNewer, remote.UpdatedAt);
		Log.RemoteChoice(logger, acceptRemote ? "accepted" : "declined", remoteIsNewer ? "newer" : "older", book.ContentHash);
		return acceptRemote ? remoteLocator : localLocator;
	}

	/// <summary>
	/// Called when the app comes back to the foreground with a book open: checks whether
	/// another device has synced a newer position for this book since this device last saved
	/// or was asked about one, and if so offers to jump to it. Returns the locator to move the
	/// already-open reader to, or null to stay put (nothing newer, positions already agree,
	/// signed out, offline, or the user declined).
	/// </summary>
	public async Task<EpubLocator?> CheckForNewerRemotePositionAsync()
	{
		if (Book is not { } book || string.IsNullOrEmpty(book.ContentHash))
		{
			Log.RefocusSkippedNoBook(logger);
			return null;
		}

		if (isResolvingRemotePosition)
		{
			Log.SkippedBusy(logger, refocusTrigger, book.ContentHash);
			return null;
		}

		DateTimeOffset knownAt = knownPositionAtDeactivation ?? latestKnownPositionAt;
		knownPositionAtDeactivation = null;
		isResolvingRemotePosition = true;
		try
		{
			RemoteReadingPosition? remote;
			using (CancellationTokenSource timeoutCts = new(remotePositionLookupTimeout))
			{
				try
				{
					remote = await syncService.TryPullPositionAsync(book.ContentHash, timeoutCts.Token);
				}
				catch (OperationCanceledException exception)
				{
					Log.RefocusLookupTimedOut(logger, exception, book.ContentHash);
					return null;
				}
			}

			// The user may have opened a different book while the lookup was in flight.
			if (!ReferenceEquals(Book, book) || remote is null || string.IsNullOrWhiteSpace(remote.ResourceHref))
			{
				Log.RefocusNoRemotePosition(logger, book.ContentHash);
				return null;
			}

			return await OfferIfNewerAsync(book, remote, knownAt, refocusTrigger);
		}
		finally
		{
			isResolvingRemotePosition = false;
		}
	}

	/// <summary>
	/// Offers to move to a synced position if it's newer than <paramref name="knownAt"/> and somewhere else than
	/// the reader is now. Returns the locator to move the reader to, or null to stay put.
	/// </summary>
	async Task<EpubLocator?> OfferIfNewerAsync(BookSummary book, RemoteReadingPosition remote, DateTimeOffset knownAt, string trigger)
	{
		if (remote.UpdatedAt <= knownAt)
		{
			Log.NotNewer(logger, trigger, book.ContentHash, remote.UpdatedAt, knownAt);
			return null;
		}

		NoteNewestRemotePosition(remote);
		NoteSyncedPosition(remote.UpdatedAt);
		EpubLocator remoteLocator = new(remote.ResourceHref, remote.Page, remote.PageCount, remote.CharOffset);
		if (IsSamePosition(Locator, remoteLocator))
		{
			Log.SamePosition(logger, trigger, book.ContentHash);
			return null;
		}

		bool acceptRemote = await PromptToAdoptRemotePositionAsync(remoteIsNewer: true, remote.UpdatedAt);
		Log.NewerChoice(logger, trigger, acceptRemote ? "accepted" : "declined", book.ContentHash);
		if (!ReferenceEquals(Book, book))
		{
			return null;
		}

		// Positions synced while the prompt waited are covered by the answer: accepted, the reader goes to the newest;
		// declined, none of them is offered again.
		if (newestRemotePosition is { } newest && newest.UpdatedAt > remote.UpdatedAt)
		{
			Log.NewerWhileAsking(logger, trigger, book.ContentHash, newest.UpdatedAt);
			NoteSyncedPosition(newest.UpdatedAt);
			remoteLocator = new(newest.ResourceHref, newest.Page, newest.PageCount, newest.CharOffset);
		}

		if (!acceptRemote)
		{
			return null;
		}

		// Also keeps the reader's bound StartLocator current, so a WebView recovery reload
		// (EpubReaderView.RecoverReaderIfNeededAsync) resumes at the adopted position too.
		Locator = remoteLocator;
		return remoteLocator;
	}

	/// <summary>
	/// Starts watching the open book's synced position, so a position saved on another device while this one has the
	/// book open is offered straight away, not only when the app regains focus. Does nothing if it's already watched.
	/// The reader page calls this when it appears; opening a book calls it too.
	/// </summary>
	public void WatchRemotePosition()
	{
		if (Book is not { } book || string.IsNullOrEmpty(book.ContentHash))
		{
			return;
		}

		if (remotePositionWatch is not null && string.Equals(watchedContentHash, book.ContentHash, StringComparison.Ordinal))
		{
			return;
		}

		StopWatchingRemotePosition();
		watchedContentHash = book.ContentHash;
		// The handler only starts an offer, without waiting for the answer: the stream would wait with it, and every
		// position the other device saved meanwhile would come in, and be offered, only after it.
		remotePositionWatch = syncService.WatchPosition(
			book.ContentHash,
			remote => MainThread.InvokeOnMainThreadAsync(() => OnRemotePositionChanged(book, remote)));
	}

	/// <summary>Stops <see cref="WatchRemotePosition"/>. The reader page calls this when it disappears.</summary>
	public void StopWatchingRemotePosition()
	{
		remotePositionWatch?.Dispose();
		remotePositionWatch = null;
		watchedContentHash = null;
	}

	/// <summary>
	/// A position change from the watch, on the UI thread. It's also how this device's own pushes come back, which
	/// aren't newer than <see cref="latestKnownPositionAt"/>, so they're ignored. One that comes while another offer
	/// is on screen is only noted: that offer's answer covers it.
	/// </summary>
	void OnRemotePositionChanged(BookSummary book, RemoteReadingPosition remote)
	{
		if (!ReferenceEquals(Book, book))
		{
			return;
		}

		NoteNewestRemotePosition(remote);
		if (isResolvingRemotePosition)
		{
			Log.SkippedBusy(logger, liveTrigger, book.ContentHash);
			return;
		}

		isResolvingRemotePosition = true;
		_ = OfferWatchedPositionAsync(book, remote);
	}

	async Task OfferWatchedPositionAsync(BookSummary book, RemoteReadingPosition remote)
	{
		try
		{
			if (await OfferIfNewerAsync(book, remote, latestKnownPositionAt, liveTrigger) is { } locator)
			{
				SyncedPositionAccepted?.Invoke(this, locator);
			}
		}
		catch (Exception exception)
		{
			Log.OfferFailed(logger, exception, book.ContentHash);
		}
		finally
		{
			isResolvingRemotePosition = false;
		}
	}

	/// <summary>
	/// Records what this device knew when the app lost focus, for the next refocus check (see
	/// <see cref="knownPositionAtDeactivation"/>). Keeps the earliest snapshot if focus is lost
	/// more than once before a check consumes it.
	/// </summary>
	public void NoteAppDeactivated() => knownPositionAtDeactivation ??= latestKnownPositionAt;

	void NoteNewestRemotePosition(RemoteReadingPosition remote)
	{
		if (newestRemotePosition is null || remote.UpdatedAt > newestRemotePosition.UpdatedAt)
		{
			newestRemotePosition = remote;
		}
	}

	/// <summary>
	/// A synced position has been offered, or adopted: it's known, and so is it for the next refocus check, whose
	/// snapshot from before it (see <see cref="knownPositionAtDeactivation"/>) would offer it again otherwise. The
	/// reader's own position, once it moves there, is this device's layout of it, not the same character, so it
	/// doesn't match.
	/// </summary>
	void NoteSyncedPosition(DateTimeOffset updatedAt)
	{
		NoteKnownPosition(updatedAt);
		if (knownPositionAtDeactivation < updatedAt)
		{
			knownPositionAtDeactivation = updatedAt;
		}
	}

	void NoteKnownPosition(DateTimeOffset updatedAt)
	{
		if (updatedAt > latestKnownPositionAt)
		{
			latestKnownPositionAt = updatedAt;
		}
	}

	static bool IsSamePosition(EpubLocator a, EpubLocator b) =>
		string.Equals(a.ResourceHref, b.ResourceHref, StringComparison.Ordinal) &&
		(a.CharOffset >= 0 && b.CharOffset >= 0 ? a.CharOffset == b.CharOffset : a.Page == b.Page);

	/// <summary>
	/// Asks the user before jumping to a reading position synced from another device, rather
	/// than silently adopting whichever side has the newer timestamp: date/time comparisons
	/// are an imperfect proxy for "where the reader actually wants to be" (e.g. a device that
	/// was left open, or a locator that predates a since-abandoned re-read), so the choice --
	/// framed as advancing to a later position or rewinding to an earlier one -- is left to
	/// the user instead.
	/// </summary>
	static Task<bool> PromptToAdoptRemotePositionAsync(bool remoteIsNewer, DateTimeOffset remoteUpdatedAt)
	{
		string when = remoteUpdatedAt.ToLocalTime().ToString("g");
		string title = remoteIsNewer ? "Continue from another device?" : "Different reading position found";
		string message = remoteIsNewer
			? $"You read further on another device on {when}. Advance to that position?"
			: $"A reading position from another device on {when} is behind where you are now. Rewind to that position?";
		string acceptLabel = remoteIsNewer ? "Advance" : "Rewind";
		return Shell.Current.DisplayAlertAsync(title, message, acceptLabel, "Stay Here");
	}

	[RelayCommand]
	async Task ExitReaderAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		await Shell.Current.GoToAsync("..");
	}

	/// <summary>
	/// Records the position the reader reports. With <paramref name="isSetByApp"/> (the reader arrived where the app
	/// sent it: the book's start position, or one synced from another device) it's saved on this device but not
	/// synced: it isn't a new reading position, and syncing it, stamped now, made another device offer it back, which
	/// then synced its own copy back here, and so on.
	/// </summary>
	public async Task UpdateLocatorAsync(EpubLocator locator, bool isSetByApp = false)
	{
		EpubLocator previousLocator = Locator;
		Locator = locator;
		if (Book is null || string.IsNullOrWhiteSpace(locator.ResourceHref))
		{
			return;
		}

		DateTimeOffset updatedAt = DateTimeOffset.UtcNow;
		Log.LocatorReported(logger, Book.Id, locator.ResourceHref, locator.Page, locator.PageCount, locator.CharOffset);
		await catalogService.SaveLocatorAsync(Book.Id, locator.ResourceHref, locator.Page, locator.PageCount, locator.CharOffset);

		// The reader also re-reports the unchanged position whenever it re-paginates -- e.g. the
		// relayout when the app returns to the foreground. Only an actual move counts as a new
		// reading position: stamping a relayout as "now" would both mask a newer position synced
		// from another device (see CheckForNewerRemotePositionAsync) and push this device's stale
		// position over it.
		if (IsSamePosition(previousLocator, locator))
		{
			return;
		}

		// A move the app made supersedes any of the user's still waiting to be pushed: sent after it, that older
		// position would overwrite another device's that was just accepted, stamped as the newer.
		if (isSetByApp)
		{
			syncService.CancelPendingPush();
			return;
		}

		NoteKnownPosition(updatedAt);
		if (!string.IsNullOrWhiteSpace(Book.ContentHash))
		{
			_ = syncService.SchedulePush(Book.ContentHash, locator.ResourceHref, locator.CharOffset, locator.Page, locator.PageCount, updatedAt);
		}
	}

	public Task FlushPendingSyncAsync() => syncService.FlushPendingPushAsync();

	static partial class Log
	{
		[LoggerMessage(Level = LogLevel.Information, Message = "Reader init: book {BookId} opening at ResourceHref={ResourceHref}, Page={Page}, PageCount={PageCount}, CharOffset={CharOffset}.")]
		public static partial void Opening(ILogger logger, string bookId, string resourceHref, int page, int pageCount, int charOffset);

		[LoggerMessage(Level = LogLevel.Debug, Message = "Local locator for {ContentHash}: ResourceHref={ResourceHref}, Page={Page}, PageCount={PageCount}, CharOffset={CharOffset}, LastOpenedAt={LastOpenedAt}.")]
		public static partial void LocalLocator(ILogger logger, string contentHash, string resourceHref, int page, int pageCount, int charOffset, DateTimeOffset? lastOpenedAt);

		[LoggerMessage(Level = LogLevel.Information, Message = "No ContentHash for book {BookId}; skipping remote position lookup.")]
		public static partial void NoContentHash(ILogger logger, string bookId);

		[LoggerMessage(Level = LogLevel.Warning, Message = "Remote position lookup for {ContentHash} timed out.")]
		public static partial void RemoteLookupTimedOut(ILogger logger, Exception exception, string contentHash);

		[LoggerMessage(Level = LogLevel.Information, Message = "No remote position found for {ContentHash}.")]
		public static partial void NoRemotePosition(ILogger logger, string contentHash);

		[LoggerMessage(Level = LogLevel.Debug, Message = "Remote locator for {ContentHash}: ResourceHref={ResourceHref}, Page={Page}, PageCount={PageCount}, CharOffset={CharOffset}, UpdatedAt={UpdatedAt}.")]
		public static partial void RemoteLocator(ILogger logger, string contentHash, string resourceHref, int page, int pageCount, int charOffset, DateTimeOffset updatedAt);

		[LoggerMessage(Level = LogLevel.Information, Message = "Adopting remote locator for {ContentHash} without prompting (no local position, or positions already match).")]
		public static partial void AdoptingRemoteWithoutPrompt(ILogger logger, string contentHash);

		[LoggerMessage(Level = LogLevel.Information, Message = "User {Choice} the {Direction} synced position for {ContentHash}.")]
		public static partial void RemoteChoice(ILogger logger, string choice, string direction, string contentHash);

		[LoggerMessage(Level = LogLevel.Information, Message = "Refocus check skipped: no open book with a content hash.")]
		public static partial void RefocusSkippedNoBook(ILogger logger);

		[LoggerMessage(Level = LogLevel.Information, Message = "{Trigger} check skipped for {ContentHash}: a position lookup or prompt is already in progress.")]
		public static partial void SkippedBusy(ILogger logger, string trigger, string contentHash);

		[LoggerMessage(Level = LogLevel.Warning, Message = "Remote position lookup on refocus for {ContentHash} timed out.")]
		public static partial void RefocusLookupTimedOut(ILogger logger, Exception exception, string contentHash);

		[LoggerMessage(Level = LogLevel.Information, Message = "Refocus check for {ContentHash}: no synced position (signed out, offline, or none stored).")]
		public static partial void RefocusNoRemotePosition(ILogger logger, string contentHash);

		// Debug, not Information: every position this device pushes comes back through the watch and lands here.
		[LoggerMessage(Level = LogLevel.Debug, Message = "{Trigger} check for {ContentHash}: synced position from {RemoteUpdatedAt} is not newer than this device's {KnownAt}.")]
		public static partial void NotNewer(ILogger logger, string trigger, string contentHash, DateTimeOffset remoteUpdatedAt, DateTimeOffset knownAt);

		[LoggerMessage(Level = LogLevel.Information, Message = "{Trigger} check for {ContentHash}: newer synced position matches the current one.")]
		public static partial void SamePosition(ILogger logger, string trigger, string contentHash);

		[LoggerMessage(Level = LogLevel.Information, Message = "{Trigger} check: user {Choice} the newer synced position for {ContentHash}.")]
		public static partial void NewerChoice(ILogger logger, string trigger, string choice, string contentHash);

		[LoggerMessage(Level = LogLevel.Information, Message = "{Trigger} check for {ContentHash}: a newer position, from {UpdatedAt}, was synced while asking; the answer covers it.")]
		public static partial void NewerWhileAsking(ILogger logger, string trigger, string contentHash, DateTimeOffset updatedAt);

		[LoggerMessage(Level = LogLevel.Error, Message = "Could not offer the synced position for {ContentHash}.")]
		public static partial void OfferFailed(ILogger logger, Exception exception, string contentHash);

		[LoggerMessage(Level = LogLevel.Debug, Message = "Reader reported locator for book {BookId}: ResourceHref={ResourceHref}, Page={Page}, PageCount={PageCount}, CharOffset={CharOffset}.")]
		public static partial void LocatorReported(ILogger logger, string bookId, string resourceHref, int page, int pageCount, int charOffset);
	}
}