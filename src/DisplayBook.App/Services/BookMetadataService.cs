using System.Diagnostics;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;
using DisplayBook.App.Services.BookMetadata;
using Microsoft.Extensions.Logging;

namespace DisplayBook.App.Services;

public sealed partial class BookMetadataService(
	GoogleBooksClient googleBooks,
	OpenLibraryClient openLibrary,
	IHttpClientFactory httpClientFactory,
	ILogger<BookMetadataService> logger) : IBookMetadataService
{

	static readonly string[] array = [".jpg", ".jpeg", ".png", ".webp", ".gif"];

	public async Task<BookMetadataFetchResult> FetchMetadataAsync(BookSummary book, CancellationToken cancellationToken)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		string? apiKey = await GoogleBooksOptions.GetApiKeyAsync();
		string? isbn = string.IsNullOrWhiteSpace(book.Isbn) ? null : book.Isbn;

		List<Exception> failures = [];
		bool anyProviderRespondedCleanly = false;
		FetchedBookMetadata? result = null;

		// Each source in turn, until one finds the book. A source that fails is noted and the next one tried.
		foreach ((string providerName, Func<Task<FetchedBookMetadata?>> search) in Searches(book, isbn, apiKey, cancellationToken))
		{
			try
			{
				result = await search();
				anyProviderRespondedCleanly = true;
			}
			catch (Exception exception) when (exception is BookMetadataRateLimitedException or BookMetadataFetchException or HttpRequestException or TaskCanceledException)
			{
				Log.ProviderFailed(logger, exception, providerName, book.Id);
				failures.Add(exception);
			}

			if (result is not null)
			{
				break;
			}
		}

		stopwatch.Stop();

		if (result is not null)
		{
			Log.Matched(logger, book.Id, result.SourceProvider, stopwatch.ElapsedMilliseconds);
			return new BookMetadataFetchResult(BookMetadataFetchStatus.Found, result, stopwatch.Elapsed, null);
		}

		// A source that came back clean (even with no match) is stronger signal than an
		// earlier hiccup elsewhere in the chain — report a genuine "not found" over a stale
		// rate-limit/network error from a source that got successfully worked around.
		// Otherwise every source failed, so there's at least one failure to report.
		if (anyProviderRespondedCleanly)
		{
			Log.NoMatch(logger, book.Id, stopwatch.ElapsedMilliseconds);
			return new BookMetadataFetchResult(BookMetadataFetchStatus.NotFound, null, stopwatch.Elapsed, "No match found on Google Books or Open Library.");
		}

		if (failures.OfType<BookMetadataRateLimitedException>().FirstOrDefault() is { } rateLimited)
		{
			Log.RateLimited(logger, book.Id, stopwatch.ElapsedMilliseconds);
			return new BookMetadataFetchResult(BookMetadataFetchStatus.RateLimited, null, stopwatch.Elapsed, rateLimited.Message);
		}

		Exception lastFailure = failures[^1];
		Log.AllSourcesFailed(logger, lastFailure, book.Id, stopwatch.ElapsedMilliseconds);
		return new BookMetadataFetchResult(BookMetadataFetchStatus.NetworkError, null, stopwatch.Elapsed, lastFailure.Message);
	}

	// The lookups, in the order they're tried: by ISBN where the book has one, then by title and author; Google Books
	// before Open Library.
	List<(string ProviderName, Func<Task<FetchedBookMetadata?>> Search)> Searches(BookSummary book, string? isbn, string? apiKey, CancellationToken cancellationToken)
	{
		List<(string, Func<Task<FetchedBookMetadata?>>)> searches = [];
		if (isbn is not null)
		{
			searches.Add(("Google Books (ISBN)", () => googleBooks.SearchByIsbnAsync(isbn, apiKey, cancellationToken)));
		}

		searches.Add(("Google Books (search)", () => googleBooks.SearchByTitleAuthorAsync(book.Title, book.Author, apiKey, cancellationToken)));
		if (isbn is not null)
		{
			searches.Add(("Open Library (ISBN)", () => openLibrary.SearchByIsbnAsync(isbn, cancellationToken)));
		}

		searches.Add(("Open Library (search)", () => openLibrary.SearchByTitleAuthorAsync(book.Title, book.Author, cancellationToken)));
		return searches;
	}

	public async Task<string> DownloadCoverAsync(string bookId, string coverUrl, CancellationToken cancellationToken)
	{
		string extension = ExtensionFor(coverUrl);
		string relativePath = BookStorageService.GetCoverRelativePath(bookId, extension);
		string destinationPath = BookStorageService.GetCoverFilePath(bookId, extension);
		Directory.CreateDirectory(BookStorageService.CoversRoot);

		HttpClient client = httpClientFactory.CreateClient();
		using HttpResponseMessage response = await client.GetAsync(coverUrl, cancellationToken);
		response.EnsureSuccessStatusCode();
		Stream contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
		await using FileStream file = File.Create(destinationPath);
		await contentStream.CopyToAsync(file, cancellationToken);
		return relativePath;
	}

	static string ExtensionFor(string url)
	{
		string path = url.ToLowerInvariant().Split('?')[0];
		string? match = array
			.FirstOrDefault(ext => path.EndsWith(ext, StringComparison.Ordinal));
		return match switch
		{
			null => ".jpg",
			".jpeg" => ".jpg",
			_ => match,
		};
	}

	static partial class Log
	{
		[LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} lookup for {BookId} failed; trying the next source.")]
		public static partial void ProviderFailed(ILogger logger, Exception exception, string provider, string bookId);

		[LoggerMessage(Level = LogLevel.Information, Message = "Metadata lookup for {BookId} matched via {Provider} in {ElapsedMs}ms.")]
		public static partial void Matched(ILogger logger, string bookId, BookMetadataProvider provider, long elapsedMs);

		[LoggerMessage(Level = LogLevel.Information, Message = "Metadata lookup for {BookId} found no match after {ElapsedMs}ms.")]
		public static partial void NoMatch(ILogger logger, string bookId, long elapsedMs);

		[LoggerMessage(Level = LogLevel.Warning, Message = "Metadata lookup for {BookId} exhausted every source after {ElapsedMs}ms; last failure was a rate limit.")]
		public static partial void RateLimited(ILogger logger, string bookId, long elapsedMs);

		[LoggerMessage(Level = LogLevel.Error, Message = "Metadata lookup for {BookId} failed on every source after {ElapsedMs}ms.")]
		public static partial void AllSourcesFailed(ILogger logger, Exception exception, string bookId, long elapsedMs);
	}
}