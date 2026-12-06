using DisplayBook.App.Models;
using DisplayBook.App.Services;
using DisplayBook.DeviceTests.Support;

namespace DisplayBook.DeviceTests.Tests;

[Category(TestCategory.OpdsCatalogCache)]
public sealed partial class OpdsCatalogCacheTests : AppDataTest, IDisposable
{
	const string feedUrl = "http://calibre.local:8080/opds/navcatalog/4f";

	static readonly string cacheFolder = Path.Combine(BookStorageService.ContentRoot, "Cache");

	readonly OpdsCatalogCache cache = new();

	public void Dispose() => cache.Dispose();

	static OpdsFeed MakeFeed(string title) => new()
	{
		Title = title,
		Entries =
		[
			new OpdsEntry { Id = "1", Title = "Elric of Melniboné" },
			new OpdsEntry { Id = "2", Title = "The Sailor on the Seas of Fate" },
		],
	};

	[Fact]
	public async Task Get_NothingCached_ReturnsNull()
	{
		Assert.Null(await cache.GetAsync(feedUrl));
	}

	[Fact]
	public async Task Set_ThenGet_RoundTripsTheFeed()
	{
		await cache.SetAsync(MakeFeed("By Author"), feedUrl);

		OpdsFeed? cached = await cache.GetAsync(feedUrl);

		Assert.NotNull(cached);
		Assert.Equal("By Author", cached.Title);
		Assert.Equal(["Elric of Melniboné", "The Sailor on the Seas of Fate"], cached.Entries.Select(entry => entry.Title));
	}

	[Fact]
	public async Task Get_TrailingSlashVariant_FindsTheSameEntry()
	{
		await cache.SetAsync(MakeFeed("By Author"), feedUrl);

		Assert.Equal("By Author", (await cache.GetAsync(feedUrl + "/"))?.Title);
	}

	[Fact]
	public async Task Get_OtherPath_IsAMiss()
	{
		await cache.SetAsync(MakeFeed("By Author"), feedUrl);

		Assert.Null(await cache.GetAsync("http://calibre.local:8080/opds/navcatalog/4e"));
	}

	// Calibre's next page of a feed, and a search, differ from the first page only by the query.
	[Fact]
	public async Task Get_OtherQuery_IsAMiss()
	{
		await cache.SetAsync(MakeFeed("Page 1"), feedUrl);
		await cache.SetAsync(MakeFeed("Page 2"), feedUrl + "?offset=50");

		Assert.Equal("Page 1", (await cache.GetAsync(feedUrl))?.Title);
		Assert.Equal("Page 2", (await cache.GetAsync(feedUrl + "?offset=50"))?.Title);
		Assert.Equal("Page 2", (await cache.GetAsync(feedUrl + "/?offset=50#top"))?.Title);
		Assert.Null(await cache.GetAsync(feedUrl + "?offset=100"));
	}

	// The query's values are the server's to interpret, so a different case is a different feed; the host's case
	// doesn't matter.
	[Fact]
	public async Task Get_QueryCaseMatters_HostCaseDoesNot()
	{
		await cache.SetAsync(MakeFeed("Moorcock"), feedUrl + "?query=Moorcock");

		Assert.Equal("Moorcock", (await cache.GetAsync("http://CALIBRE.local:8080/opds/navcatalog/4f?query=Moorcock"))?.Title);
		Assert.Null(await cache.GetAsync(feedUrl + "?query=moorcock"));
	}

	[Fact]
	public async Task Get_OlderThanMaxAge_ReturnsNull()
	{
		await cache.SetAsync(MakeFeed("By Author"), feedUrl);
		await Task.Delay(50);

		Assert.Null(await cache.GetAsync(feedUrl, maxAge: TimeSpan.FromMilliseconds(1)));
		Assert.NotNull(await cache.GetAsync(feedUrl, maxAge: TimeSpan.FromHours(1)));
	}

	[Fact]
	public async Task Remove_DeletesOnlyThatFeed()
	{
		const string otherUrl = "http://calibre.local:8080/opds/navcatalog/4e";
		await cache.SetAsync(MakeFeed("By Author"), feedUrl);
		await cache.SetAsync(MakeFeed("By Series"), otherUrl);

		await cache.RemoveAsync(feedUrl);

		Assert.Null(await cache.GetAsync(feedUrl));
		Assert.NotNull(await cache.GetAsync(otherUrl));
	}

	[Fact]
	public async Task Clear_DeletesEveryFeed()
	{
		await cache.SetAsync(MakeFeed("By Author"), feedUrl);

		await cache.ClearAsync();

		Assert.Null(await cache.GetAsync(feedUrl));
		Assert.False(Directory.Exists(cacheFolder));
	}

	[Fact]
	public async Task Get_CorruptEntry_ReturnsNull()
	{
		await cache.SetAsync(MakeFeed("By Author"), feedUrl);
		string file = Assert.Single(Directory.GetFiles(cacheFolder));
		await File.WriteAllTextAsync(file, "{ not json");

		Assert.Null(await cache.GetAsync(feedUrl));
	}

	[Fact]
	public async Task BlankUrl_IsNeverCached()
	{
		await cache.SetAsync(MakeFeed("Nowhere"), "  ");

		Assert.Null(await cache.GetAsync("  "));
		Assert.False(Directory.Exists(cacheFolder));
	}
}
