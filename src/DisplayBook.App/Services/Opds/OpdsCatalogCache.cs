using System.Text.Json;
using System.Text.Json.Serialization;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;

namespace DisplayBook.App.Services;

/// <summary>
/// JSON-file-backed cache of OPDS feeds (one file per feed, stored under
/// <c>Opds/Cache/</c> in the app data directory). Entries are keyed by the normalized feed
/// URL plus its query string: a search, or the next page of a paged feed (Calibre's
/// <c>?offset=</c>), differs from the first page only by the query, so each needs an entry of
/// its own. The parser is stateless; this is the single place feeds are persisted.
/// </summary>
public sealed partial class OpdsCatalogCache : IOpdsCatalogCache, IDisposable
{
	const string folderName = "Cache";
	const string fileNamePrefix = "feed-";

	static readonly JsonSerializerOptions serializerOptions = new()
	{
		WriteIndented = false,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
		Converters =
		{
			new StringDictionaryConverter(),
		},
	};

	static readonly OpdsJsonContext serializerContext = new(serializerOptions);

	readonly string folderPath = Path.Combine(BookStorageService.ContentRoot, folderName);
	readonly SemaphoreSlim gate = new(1, 1);

	public async Task<OpdsFeed?> GetAsync(string url, TimeSpan? maxAge = null, CancellationToken cancellationToken = default)
	{
		string? filePath = GetFilePath(url);
		if (filePath == null || !File.Exists(filePath))
		{
			return null;
		}

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (!File.Exists(filePath))
			{
				return null;
			}

			string json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
			OpdsFeedCacheEntry? entry = JsonSerializer.Deserialize(json, serializerContext.OpdsFeedCacheEntry);
			if (entry == null || string.IsNullOrEmpty(entry.SerializedFeed))
			{
				return null;
			}

			if (maxAge.HasValue && DateTime.UtcNow - entry.CachedAt > maxAge.Value)
			{
				return null;
			}

			OpdsFeed? feed = JsonSerializer.Deserialize(entry.SerializedFeed, serializerContext.OpdsFeed);
			if (feed == null)
			{
				return null;
			}

			feed.Entries ??= [];
			return feed;
		}
		catch (Exception)
		{
			// A corrupt entry is skipped; the caller will re-fetch.
			return null;
		}
		finally
		{
			gate.Release();
		}
	}

	public async Task SetAsync(OpdsFeed feed, string url, string? parentPath = null, string? serverId = null, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(feed);

		string? filePath = GetFilePath(url);
		if (filePath == null)
		{
			return;
		}

		string identity = CacheIdentity(url);
		OpdsFeedCacheEntry entry = new()
		{
			CacheKey = fileNameFor(identity),
			Url = identity,
			Title = feed.Title ?? string.Empty,
			ParentPath = parentPath ?? string.Empty,
			ServerId = serverId,
			CachedAt = DateTime.UtcNow,
			EntryCount = feed.Entries?.Count ?? 0,
			SerializedFeed = JsonSerializer.Serialize(feed, serializerContext.OpdsFeed),
		};

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			Directory.CreateDirectory(folderPath);
			string json = JsonSerializer.Serialize(entry, serializerContext.OpdsFeedCacheEntry);
			await File.WriteAllTextAsync(filePath, json, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			gate.Release();
		}
	}

	public async Task RemoveAsync(string url, CancellationToken cancellationToken = default)
	{
		string? filePath = GetFilePath(url);
		if (filePath == null || !File.Exists(filePath))
		{
			return;
		}

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (File.Exists(filePath))
			{
				File.Delete(filePath);
			}
		}
		finally
		{
			gate.Release();
		}
	}

	public async Task ClearAsync(CancellationToken cancellationToken = default)
	{
		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Directory.Exists(folderPath))
			{
				Directory.Delete(folderPath, recursive: true);
			}
		}
		finally
		{
			gate.Release();
		}
	}

	string? GetFilePath(string url)
	{
		string identity = CacheIdentity(url);
		return identity.Length == 0 ? null : Path.Combine(folderPath, fileNameFor(identity));
	}

	/// <summary>
	/// What a feed is cached under: <see cref="OpdsUrlNormalizer"/>'s form of the URL (which
	/// leaves the query out, as matching a URL to a saved server should) with the query put back.
	/// The query's case is kept, since its values are the server's to interpret.
	/// </summary>
	static string CacheIdentity(string url)
	{
		string normalized = OpdsUrlNormalizer.Normalize(url).ToLowerInvariant();
		if (normalized.Length == 0)
		{
			return normalized;
		}

		string trimmed = url.Trim();
		int fragmentIndex = trimmed.IndexOf('#');
		if (fragmentIndex >= 0)
		{
			trimmed = trimmed[..fragmentIndex];
		}

		int queryIndex = trimmed.IndexOf('?');
		return queryIndex >= 0 && queryIndex < trimmed.Length - 1 ? normalized + trimmed[queryIndex..] : normalized;
	}

	static string fileNameFor(string identity)
	{
		byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity));
		return $"{fileNamePrefix}{Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}.json";
	}

	public void Dispose()
	{
		gate.Dispose();
	}
}
