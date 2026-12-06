using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;
using DisplayBook.App.Services;
using DisplayBook.App.Services.Opds;
using Microsoft.Extensions.Logging;

namespace DisplayBook.App.ViewModels;

/// <summary>
/// Drives the OPDS catalog page: renders one feed at a time with breadcrumbs,
/// pagination, optional search, and drills down into sub-catalogs or book details.
/// Books can also be picked one at a time, in bulk, or all at once and queued for
/// download straight from the feed, which reports progress in the download popup.
/// </summary>
public sealed partial class OpdsCatalogViewModel(
	IOpdsParserService parser,
	IOpdsCatalogCache cache,
	IOpdsEntryStagingCache entryStaging,
	IDownloadQueueService queue,
	DownloadCenterViewModel downloads,
	OpdsCoverImages coverImages,
	ILogger<OpdsCatalogViewModel> logger) : ObservableObject, IDisposable
{
	readonly IOpdsParserService parser = parser;

	/// <summary>Cover images for the entries, signed in where the server needs it.</summary>
	internal OpdsCoverImages CoverImages { get; } = coverImages;
	readonly IOpdsCatalogCache cache = cache;
	readonly IOpdsEntryStagingCache entryStaging = entryStaging;
	readonly IDownloadQueueService queue = queue;
	readonly DownloadCenterViewModel downloads = downloads;
	readonly ILogger<OpdsCatalogViewModel> logger = logger;
	readonly List<Crumb> crumbs = [];
	string? serverId;
	string? currentUrl;
	string? nextPageUrl;
	bool offeringSections;
	CancellationTokenSource? loadCts;
	bool disposed;

	public ObservableCollection<CatalogEntryModel> Entries { get; } = [];

	public IReadOnlyList<Crumb> Crumbs => crumbs;

	/// <summary>
	/// Breadcrumb trail rendered as a single line, e.g. "Root › Fiction › Sci-Fi".
	/// </summary>
	public string CrumbsText => string.Join("  ›  ", crumbs.Select(c => c.Title));

	[ObservableProperty]
	public partial string Title { get; set; } = "Catalog";

	[ObservableProperty]
	public partial string? Subtitle { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	public partial string? StatusMessage { get; set; }

	[ObservableProperty]
	public partial bool CanGoBack { get; set; }

	/// <summary>
	/// True when the server has more of the current feed on further pages. They're loaded as the list is scrolled
	/// near its end (<see cref="LoadMoreCommand"/>) and added to it.
	/// </summary>
	[ObservableProperty]
	public partial bool HasMorePages { get; set; }

	[ObservableProperty]
	public partial bool IsLoadingMore { get; set; }

	/// <summary>
	/// The sections of a catalog whose start page only lists them (Calibre's By Newest, By Title, By Authors...),
	/// offered in a dropdown instead of a page of folders. Empty for a catalog that starts with books.
	/// </summary>
	public ObservableCollection<CatalogSection> Sections { get; } = [];

	[ObservableProperty]
	public partial bool HasSections { get; set; }

	/// <summary>The section on show; choosing another opens it.</summary>
	[ObservableProperty]
	public partial CatalogSection? SelectedSection { get; set; }

	[ObservableProperty]
	public partial bool CanSearch { get; set; }

	[ObservableProperty]
	public partial string SearchText { get; set; } = string.Empty;

	/// <summary>True when the current feed holds at least one book, i.e. there is something to select.</summary>
	[ObservableProperty]
	public partial bool HasBooks { get; set; }

	[ObservableProperty]
	public partial bool IsSelectionMode { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(SelectionSummary))]
	[NotifyPropertyChangedFor(nameof(HasSelection))]
	[NotifyCanExecuteChangedFor(nameof(DownloadSelectedCommand))]
	public partial int SelectedCount { get; set; }

	public bool HasSelection => SelectedCount > 0;

	public string SelectionSummary => SelectedCount == 0
		? "Select books to download"
		: $"Download {SelectedCount} selected";

	public sealed record Crumb(string Title, string Url);

	public Task InitializeAsync(string feedUrl, string? title = null)
	{
		disposed = false;
		Title = string.IsNullOrWhiteSpace(title) ? "Catalog" : title;
		crumbs.Clear();
		crumbs.Add(new Crumb(Title, feedUrl));
		ClearSections();
		return LoadFeedAsync(feedUrl, pushCrum: false, offerSections: true);
	}

	public void OnPageDisappearing() => loadCts?.Cancel();

	internal async Task OpenEntryAsync(CatalogEntryModel model)
	{
		if (IsSelectionMode && model.IsBook)
		{
			model.IsSelected = !model.IsSelected;
			return;
		}

		string? href = GetEntryHref(model.Entry);
		if (!string.IsNullOrEmpty(href))
		{
			if (model.IsBook)
			{
				entryStaging.Stage(href, model.Entry);
				string query = $"entryUrl={Uri.EscapeDataString(href)}";
				if (!string.IsNullOrWhiteSpace(serverId))
				{
					query += $"&serverId={Uri.EscapeDataString(serverId)}";
				}

				await Shell.Current.GoToAsync($"opds/book?{query}");
			}
			else
			{
				await LoadFeedAsync(href, pushCrum: true);
			}
		}
	}

	/// <summary>Called by a card whenever its checkbox changes, to keep the selection count live.</summary>
	internal void OnEntrySelectionChanged()
		=> SelectedCount = Entries.Count(entry => entry.IsSelected);

	[RelayCommand]
	void ToggleSelectionMode() => IsSelectionMode = !IsSelectionMode;

	[RelayCommand]
	void SelectAll()
	{
		IsSelectionMode = true;
		foreach (CatalogEntryModel entry in Entries.Where(entry => entry.IsBook))
		{
			entry.IsSelected = true;
		}
	}

	[RelayCommand]
	void ClearSelection()
	{
		foreach (CatalogEntryModel entry in Entries)
		{
			entry.IsSelected = false;
		}
	}

	[RelayCommand(CanExecute = nameof(HasSelection))]
	Task DownloadSelectedAsync()
		=> DownloadAsync((CatalogEntryModel[])[.. Entries.Where(entry => entry.IsSelected)]);

	/// <summary>
	/// Queues the EPUB acquisition link of every given entry and opens the download popup.
	/// Entries the server offers in no readable format are skipped and reported rather than
	/// queued, since the importer only understands EPUB.
	/// </summary>
	/// <remarks>
	/// The popup is shown before any work happens and the work itself runs off the UI thread:
	/// picking links and handing hundreds of books to the queue takes long enough to look like
	/// a hang otherwise. Cancel all in the popup stops it part way through.
	/// </remarks>
	async Task DownloadAsync(IReadOnlyList<CatalogEntryModel> models)
	{
		if (models.Count == 0)
		{
			StatusMessage = "Select at least one book to download.";
			return;
		}

		// Snapshot off the bound models first: nothing after this point runs on the UI thread.
		(string Title, OpdsEntry Entry)[] snapshot = [.. models.Select(model => (model.Title, model.Entry))];
		IsSelectionMode = false;
		StatusMessage = null;

		// Ended on leaving, whatever happens; other batches may still be preparing alongside it.
		using DownloadCenterViewModel.Preparation preparation = downloads.BeginPreparing(snapshot.Length);
		CancellationToken token = preparation.Token;
		Progress<int> prepared = new(preparation.Report);

		// Deliberately not awaited: this task only completes when the popup is dismissed,
		// and the whole point is that it paints before the queuing starts.
		_ = downloads.ShowAsync();

		try
		{
			(int queued, int skipped) = await Task.Run(() => PrepareAndEnqueueAsync(snapshot, prepared, token), token);
			if (queued == 0)
			{
				StatusMessage = "None of the selected books are offered as EPUB.";
			}
			else if (skipped > 0)
			{
				StatusMessage = $"Skipped {skipped} book(s) not offered as EPUB.";
			}
			else
			{
				StatusMessage = null;
			}
		}
		catch (OperationCanceledException)
		{
			StatusMessage = "Downloads canceled.";
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Could not queue {Count} OPDS downloads.", snapshot.Length);
			StatusMessage = "Could not start the downloads: " + ex.Message;
		}
	}

	async Task<(int Queued, int Skipped)> PrepareAndEnqueueAsync(
		(string Title, OpdsEntry Entry)[] snapshot,
		IProgress<int> prepared,
		CancellationToken token)
	{
		List<(string BookTitle, DownloadLink Link)> jobs = [];
		int skipped = 0;
		for (int index = 0; index < snapshot.Length; index++)
		{
			token.ThrowIfCancellationRequested();
			DownloadLink? link = PickEpubLink(snapshot[index].Entry);
			if (link is null)
			{
				skipped++;
			}
			else
			{
				jobs.Add((snapshot[index].Title, link));
			}

			// Reported in chunks: one UI post per book would undo the point of this thread hop.
			if ((index + 1) % 10 == 0)
			{
				prepared.Report(index + 1);
			}
		}

		prepared.Report(snapshot.Length);
		if (jobs.Count > 0)
		{
			DownloadBatchProgress batch = await queue.EnqueueBatchAsync(jobs, server: null, token);
			if (token.IsCancellationRequested)
			{
				// Cancel all swept the queue while this batch was still being handed over,
				// so it would have missed these items entirely.
				await queue.CancelBatchAsync(batch.BatchId, CancellationToken.None);
				throw new OperationCanceledException(token);
			}
		}

		return (jobs.Count, skipped);
	}

	static DownloadLink? PickEpubLink(OpdsEntry entry)
	{
		// BuildDetailsFromEntry is network-free: the acquisition links are already in the feed.
		List<DownloadLink> links = OpdsParserService.BuildDetailsFromEntry(entry).DownloadLinks;
		return links.FirstOrDefault(link => link.IsEpub);
	}

	[RelayCommand]
	async Task NavigateBackAsync()
	{
		if (crumbs.Count > 1)
		{
			await LoadPreviousCrumbAsync();
			return;
		}

		await Shell.Current.GoToAsync("..");
	}

	async Task LoadPreviousCrumbAsync()
	{
		if (crumbs.Count <= 1)
		{
			return;
		}

		await LoadFeedAsync(crumbs[^2].Url, pushCrum: false, replaceCurrentCrumb: true);
	}

	/// <summary>
	/// Adds the feed's next page to the list, when the server splits it into pages. Bound to the list's
	/// remaining-items threshold, so it runs as the reader scrolls near the end; does nothing while a page is loading
	/// or when there are no more.
	/// </summary>
	[RelayCommand]
	async Task LoadMoreAsync()
	{
		string? next = nextPageUrl;
		CancellationTokenSource? feedLoad = loadCts;
		if (next is null || IsLoading || IsLoadingMore || feedLoad is null)
		{
			return;
		}

		string? feedUrl = currentUrl;
		IsLoadingMore = true;
		try
		{
			OpdsFeed? page = await LoadFeedCoreAsync(next, feedLoad.Token);
			// Another feed may have been opened while this page loaded: its list isn't this one.
			if (page is null || feedLoad.IsCancellationRequested || currentUrl != feedUrl)
			{
				return;
			}

			AddEntries(page);
			SetNextPage(page);
		}
		catch (OperationCanceledException)
		{
			// Another feed was opened, or the page went away.
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Could not load the next page of OPDS feed {Url}", next);
			StatusMessage = "Could not load more of this catalog: " + ex.Message;
		}
		finally
		{
			IsLoadingMore = false;
		}
	}

	partial void OnSelectedSectionChanged(CatalogSection? value)
	{
		if (value is not null && !offeringSections)
		{
			// LoadFeedAsync reports its own failures, so there's nothing to observe here.
			_ = OpenSectionAsync(value);
		}
	}

	Task OpenSectionAsync(CatalogSection section)
	{
		// A section is the top of the trail: going back from it leaves the catalog.
		crumbs.Clear();
		crumbs.Add(new Crumb(section.Title, section.Url));
		ClearEntries();
		return LoadFeedAsync(section.Url, pushCrum: false);
	}

	// A start page that only lists other feeds (no books, every entry opens a feed) is a list of sections. Offers
	// them in the dropdown and returns the first, to open in its place; null for any other feed.
	CatalogSection? OfferSections(OpdsFeed feed)
	{
		if (feed.FeedType == FeedType.Acquisition || feed.Entries.Count == 0 || feed.Entries.Any(EntryHasBookContent))
		{
			return null;
		}

		List<CatalogSection> sections = [];
		foreach (OpdsEntry entry in feed.Entries)
		{
			string? href = GetEntryHref(entry);
			if (string.IsNullOrEmpty(href))
			{
				return null;
			}

			sections.Add(new CatalogSection(string.IsNullOrWhiteSpace(entry.Title) ? href : entry.Title, href));
		}

		offeringSections = true;
		try
		{
			foreach (CatalogSection section in sections)
			{
				Sections.Add(section);
			}

			HasSections = true;
			SelectedSection = sections[0];
		}
		finally
		{
			offeringSections = false;
		}

		crumbs.Clear();
		crumbs.Add(new Crumb(sections[0].Title, sections[0].Url));
		return sections[0];
	}

	void ClearSections()
	{
		offeringSections = true;
		try
		{
			SelectedSection = null;
			Sections.Clear();
			HasSections = false;
		}
		finally
		{
			offeringSections = false;
		}
	}

	[RelayCommand]
	async Task SearchAsync()
	{
		OpdsFeed? feed = CurrentFeed;
		if (feed is null)
		{
			return;
		}

		Link? search = feed.GetSearchLink();
		if (search is null)
		{
			StatusMessage = "This catalog does not offer a search interface.";
			return;
		}

		string query = SearchText.Trim();
		if (query.Length == 0)
		{
			return;
		}

		string url;
		try
		{
			url = await parser.GetSearchUrlAsync(search, query, loadCts?.Token ?? CancellationToken.None);
		}
		catch (Exception ex) when (ex is HttpRequestException or OpdsFeedException or TaskCanceledException)
		{
			logger.LogWarning(ex, "Could not read the search description {Url}", search.Href);
			StatusMessage = "Could not search this catalog: " + ex.Message;
			return;
		}

		await LoadFeedAsync(url, pushCrum: true);
	}

	/// <summary>What the catalog says when the server refused the request for want of a (right) sign-in.</summary>
	internal const string UnauthorizedMessage =
		"This server asks for a user name and password, and doesn't accept the ones saved (if any). Add or correct them " +
		"on the servers page: Edit, beside the server.";

	OpdsFeed? CurrentFeed { get; set; }

	async Task LoadFeedAsync(string url, bool pushCrum, bool replaceCurrentCrumb = false, bool offerSections = false)
	{
		if (loadCts is not null)
		{
			await loadCts.CancelAsync();
		}

		CancellationTokenSource cts = new();
		loadCts = cts;
		try
		{
			IsLoading = true;
			StatusMessage = null;

			OpdsFeed? feed = await LoadFeedCoreAsync(url, cts.Token);
			if (cts.Token.IsCancellationRequested || feed is null)
			{
				return;
			}

			// A start page of sections opens its first section in its place, in the same load.
			if (offerSections && OfferSections(feed) is { } section)
			{
				url = section.Url;
				feed = await LoadFeedCoreAsync(url, cts.Token);
				if (cts.Token.IsCancellationRequested || feed is null)
				{
					return;
				}
			}

			if (pushCrum)
			{
				crumbs.Add(new Crumb(feed.Title, url));
			}
			else if (replaceCurrentCrumb && crumbs.Count > 1)
			{
				crumbs.RemoveAt(crumbs.Count - 1);
			}

			currentUrl = url;
			CurrentFeed = feed;
			ClearEntries();
			AddEntries(feed);
			SetNextPage(feed);

			Title = string.IsNullOrWhiteSpace(feed.Title) ? Title : feed.Title;
			Subtitle = feed.Subtitle;
			CanGoBack = crumbs.Count > 1;
			CanSearch = feed.GetSearchLink() is not null;
			OnPropertyChanged(nameof(Crumbs));
			OnPropertyChanged(nameof(CrumbsText));
		}
		catch (OperationCanceledException)
		{
			// Page went away; ignore.
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Could not load OPDS feed {Url}", url);
			StatusMessage = LoadFailureMessage(ex);
		}
		finally
		{
			if (!cts.Token.IsCancellationRequested)
			{
				IsLoading = false;
			}
		}
	}

	// A server that refused for want of a (right) sign-in says where to fix it; anything else, what went wrong.
	static string LoadFailureMessage(Exception ex) =>
		ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized }
			? UnauthorizedMessage
			: "Could not load this catalog: " + ex.Message;

	async Task<OpdsFeed?> LoadFeedCoreAsync(string url, CancellationToken ct)
	{
		OpdsFeed? cached = await cache.GetAsync(url, TimeSpan.FromMinutes(5), ct);
		if (cached is not null)
		{
			return cached;
		}

		OpdsFeed feed = await parser.ParseFeedAsync(url, ct);
		feed.SourceUrl ??= url;
		await cache.SetAsync(feed, url, parentPath: Title, serverId: serverId, ct);
		return feed;
	}

	void ClearEntries()
	{
		Entries.Clear();
		SelectedCount = 0;
		HasBooks = false;
		nextPageUrl = null;
		HasMorePages = false;
	}

	// Adds a feed's entries (its first page, or a later one) to the list.
	void AddEntries(OpdsFeed feed)
	{
		bool isBookFeed = feed.FeedType == FeedType.Acquisition;
		foreach (OpdsEntry entry in feed.Entries)
		{
			bool isBook = isBookFeed || EntryHasBookContent(entry);
			Entries.Add(new CatalogEntryModel(entry, isBook, this) { IsSelectable = isBook && IsSelectionMode });
		}

		HasBooks = Entries.Any(model => model.IsBook);
		if (!HasBooks)
		{
			IsSelectionMode = false;
		}
	}

	void SetNextPage(OpdsFeed page)
	{
		nextPageUrl = page.Pagination?.HasNext == true ? page.Pagination.NextUrl : null;
		HasMorePages = nextPageUrl is not null;
	}

	partial void OnIsSelectionModeChanged(bool value)
	{
		foreach (CatalogEntryModel entry in Entries)
		{
			entry.IsSelectable = value && entry.IsBook;
			if (!value)
			{
				entry.IsSelected = false;
			}
		}
	}

	static bool EntryHasBookContent(OpdsEntry entry)
	{
		return entry.Links.Any(link => link.IsAcquisition() &&
			(link.Type?.Contains("epub", StringComparison.OrdinalIgnoreCase) == true ||
			 link.Type?.Contains("mobi", StringComparison.OrdinalIgnoreCase) == true ||
			 link.Type?.Contains("ebook", StringComparison.OrdinalIgnoreCase) == true));
	}

	static string? GetEntryHref(OpdsEntry entry)
	{
		Link? acquisition = entry.Links.FirstOrDefault(link => link.IsAcquisition());
		return acquisition is not null ? acquisition.Href : (entry.Links.FirstOrDefault()?.Href);
	}

	public string? CurrentUrl => currentUrl;

	public void SetServerId(string? serverId) => this.serverId = serverId;

	public void Dispose()
	{
		if (disposed)
		{
			return;
		}

		disposed = true;
		loadCts?.Cancel();
	}
}