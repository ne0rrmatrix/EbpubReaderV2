using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;
using DisplayBook.App.Services;
using Microsoft.Extensions.Logging;

namespace DisplayBook.App.ViewModels;

/// <summary>
/// Drives the OPDS book details page: renders the full metadata record for one
/// book and offers its acquisition (download) links.
/// </summary>
public sealed partial class OpdsBookViewModel : ObservableObject, IDisposable
{
	readonly IOpdsParserService parser;
	readonly IDownloadQueueService queue;
	readonly IBookCatalogService catalog;
	readonly IOpdsEntryStagingCache entryStaging;
	readonly DownloadCenterViewModel downloads;
	readonly OpdsCoverImages coverImages;
	readonly ILogger<OpdsBookViewModel> logger;
	CancellationTokenSource? loadCts;
	bool isInLibrary;
	bool isSubscribed;
	bool disposed;

	public OpdsBookViewModel(
		IOpdsParserService parser,
		IDownloadQueueService queue,
		IBookCatalogService catalog,
		IOpdsEntryStagingCache entryStaging,
		DownloadCenterViewModel downloads,
		OpdsCoverImages coverImages,
		ILogger<OpdsBookViewModel> logger)
	{
		this.parser = parser;
		this.queue = queue;
		this.catalog = catalog;
		this.entryStaging = entryStaging;
		this.downloads = downloads;
		this.coverImages = coverImages;
		this.logger = logger;
	}

	public ObservableCollection<DownloadLink> DownloadLinks { get; } = [];

	[ObservableProperty]
	public partial string Title { get; set; } = string.Empty;

	[ObservableProperty]
	public partial string? Subtitle { get; set; }

	[ObservableProperty]
	public partial string? CoverUrl { get; set; }

	public bool HasCover => !string.IsNullOrWhiteSpace(CoverUrl);

	/// <summary>The cover to show, signed in where the server needs it.</summary>
	[ObservableProperty]
	public partial ImageSource? CoverImage { get; set; }

	partial void OnCoverUrlChanged(string? value)
	{
		CoverImage = coverImages.For(value);
		OnPropertyChanged(nameof(HasCover));
	}

	[ObservableProperty]
	public partial string? Authors { get; set; }

	[ObservableProperty]
	public partial string? Publisher { get; set; }

	public bool HasPublisher => !string.IsNullOrWhiteSpace(Publisher);

	partial void OnPublisherChanged(string? value) => OnPropertyChanged(nameof(HasPublisher));

	[ObservableProperty]
	public partial string? Published { get; set; }

	[ObservableProperty]
	public partial string? Language { get; set; }

	[ObservableProperty]
	public partial string? Series { get; set; }

	public bool HasSeries => !string.IsNullOrWhiteSpace(Series);

	partial void OnSeriesChanged(string? value) => OnPropertyChanged(nameof(HasSeries));

	[ObservableProperty]
	public partial string? Description { get; set; }

	[ObservableProperty]
	public partial string? StatusMessage { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	public bool IsInLibrary
	{
		get => isInLibrary;
		private set
		{
			if (SetProperty(ref isInLibrary, value))
			{
				OnPropertyChanged(nameof(HasDownloadOptions));
			}
		}
	}

	public bool HasDownloadOptions => !IsInLibrary && DownloadLinks.Count > 0;

	public Task InitializeAsync(string entryUrl)
	{
		disposed = false;
		loadCts?.Cancel();
		CancellationTokenSource cts = new();
		loadCts = cts;
		return LoadAsync(entryUrl, cts.Token);
	}

	/// <summary>
	/// Starts listening for downloads finishing, so the page can flip to "in library".
	/// Paired with <see cref="OnPageDisappearing"/> rather than done in the constructor:
	/// this view model is transient and nothing disposes it, so a constructor subscription
	/// leaks one live listener per book page ever visited.
	/// </summary>
	public void OnPageAppearing()
	{
		Subscribe(true);

		// The download popup is hosted in a modal page, so this page is "disappeared" while it
		// is up and misses any completion that lands in the meantime. Re-check on the way back.
		_ = RefreshMembershipSafeAsync();
	}

	public void OnPageDisappearing()
	{
		loadCts?.Cancel();
		Subscribe(false);
	}

	void Subscribe(bool listening)
	{
		if (listening == isSubscribed)
		{
			return;
		}

		isSubscribed = listening;
		if (listening)
		{
			queue.ItemUpdated += OnItemUpdated;
		}
		else
		{
			queue.ItemUpdated -= OnItemUpdated;
		}
	}

	async Task LoadAsync(string entryUrl, CancellationToken ct)
	{
		IsLoading = true;
		IsInLibrary = false;
		StatusMessage = null;
		try
		{
			BookDetails details = await LoadDetailsAsync(entryUrl, ct);
			if (ct.IsCancellationRequested || disposed)
			{
				return;
			}

			ApplyDetails(details);
			await RefreshMembershipAsync(ct);
		}
		catch (OperationCanceledException)
		{
			// Page went away; ignore.
		}
		catch (Exception ex)
		{
			Log.DetailsLoadFailed(logger, ex, entryUrl);
			if (!disposed)
			{
				StatusMessage = "Could not load this book: " + ex.Message;
			}
		}
		finally
		{
			if (!ct.IsCancellationRequested)
			{
				IsLoading = false;
			}
		}
	}

	async Task<BookDetails> LoadDetailsAsync(string entryUrl, CancellationToken ct)
	{
		// Catalog navigation stages the parsed entry because some servers (notably
		// Calibre) expose only an acquisition URL for a book. Use that metadata first
		// instead of downloading the binary EPUB and attempting to parse it as XML.
		OpdsEntry? pendingEntry = entryStaging.TakePendingEntry(entryUrl);
		if (pendingEntry is not null)
		{
			BookDetails stagedDetails = await parser.ParseBookDetailsAsync(pendingEntry, ct).ConfigureAwait(false);
			Log.UsingStagedEntry(logger, entryUrl);
			return stagedDetails;
		}

		try
		{
			return await parser.ParseBookDetailsAsync(entryUrl, ct).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// Servers such as Calibre may not expose a separate detail document.
			OpdsEntry? fallbackEntry = entryStaging.TakePendingEntry(entryUrl);
			if (fallbackEntry is null)
			{
				throw;
			}

			return await parser.ParseBookDetailsAsync(fallbackEntry, ct).ConfigureAwait(false);
		}
	}

	void ApplyDetails(BookDetails details)
	{
		Title = details.Title;
		Subtitle = details.Subtitle;
		Authors = string.Join(", ", details.Authors.Where(a => !string.IsNullOrWhiteSpace(a.Name)).Select(a => a.Name));
		Publisher = details.Publisher;
		Published = details.Published?.ToString("yyyy-MM-dd");
		Language = details.Language;
		Series = details.Series;
		Description = !string.IsNullOrWhiteSpace(details.Description)
			? details.Description
			: details.Summary;
		CoverUrl = details.Cover?.ThumbnailUrl ?? details.Cover?.Url;

		// Servers such as Calibre list every format a book is stored in (MOBI, AZW3, PDF, ...).
		// Only EPUB is offered, since the importer and reader understand nothing else.
		DownloadLinks.Clear();
		foreach (DownloadLink link in details.DownloadLinks.Where(link => link.IsEpub))
		{
			DownloadLinks.Add(link);
		}

		OnPropertyChanged(nameof(HasDownloadOptions));
		if (DownloadLinks.Count == 0)
		{
			StatusMessage = "This book is not offered as EPUB.";
		}
	}

	async Task RefreshMembershipAsync(CancellationToken cancellationToken)
	{
		if (disposed || string.IsNullOrWhiteSpace(Title) || string.IsNullOrWhiteSpace(Authors))
		{
			return;
		}

		IReadOnlyList<BookSummary> books = await catalog.GetBooksAsync(cancellationToken);
		if (cancellationToken.IsCancellationRequested || disposed)
		{
			return;
		}

		IsInLibrary = books.Any(book => BookMetadataMatcher.Matches(book, Title, Authors));
	}

	async void OnItemUpdated(object? sender, DownloadItemEventArgs e)
	{
		// Only this page's book matters. Without the title check a batch download runs a full
		// library query on the UI thread once per completed book, which stalls the whole app.
		if (e.Progress.Status != DownloadStatus.Completed ||
			!string.Equals(e.Progress.BookTitle, Title, StringComparison.Ordinal))
		{
			return;
		}

		await MainThread.InvokeOnMainThreadAsync(RefreshMembershipSafeAsync);
	}

	async Task RefreshMembershipSafeAsync()
	{
		try
		{
			await RefreshMembershipAsync(CancellationToken.None);
		}
		catch (OperationCanceledException)
		{
			// The page went away while the library query was running.
		}
		catch (Exception ex)
		{
			Log.MembershipRefreshFailed(logger, ex, Title);
		}
	}

	[RelayCommand]
	async Task DownloadAsync(DownloadLink? link)
	{
		if (IsInLibrary || link is null || string.IsNullOrWhiteSpace(link.Url))
		{
			return;
		}

		StatusMessage = null;
		await EnqueueAsync(link, Title);
	}

	async Task EnqueueAsync(DownloadLink link, string bookTitle)
	{
		try
		{
			await queue.EnqueueAsync(link, bookTitle, server: null, cancellationToken: CancellationToken.None);
		}
		catch (Exception ex)
		{
			Log.EnqueueFailed(logger, ex, bookTitle);
			if (!disposed)
			{
				StatusMessage = "Could not start the download: " + ex.Message;
			}

			return;
		}

		await downloads.ShowAsync();
	}

	[RelayCommand]
	async Task GoBackAsync() => await Shell.Current.GoToAsync("..");

	public void Dispose()
	{
		if (disposed)
		{
			return;
		}

		disposed = true;
		loadCts?.Cancel();
		Subscribe(false);
	}

	static partial class Log
	{
		[LoggerMessage(Level = LogLevel.Warning, Message = "Could not load OPDS book details {Url}")]
		public static partial void DetailsLoadFailed(ILogger logger, Exception exception, string url);

		[LoggerMessage(Level = LogLevel.Debug, Message = "Using staged OPDS entry for book details {Url}.")]
		public static partial void UsingStagedEntry(ILogger logger, string url);

		[LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh OPDS library membership for {Book}.")]
		public static partial void MembershipRefreshFailed(ILogger logger, Exception exception, string book);

		[LoggerMessage(Level = LogLevel.Warning, Message = "Could not enqueue download for {Book}")]
		public static partial void EnqueueFailed(ILogger logger, Exception exception, string book);
	}
}