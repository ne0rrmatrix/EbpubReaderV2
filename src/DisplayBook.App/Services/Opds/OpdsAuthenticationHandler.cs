using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;

namespace DisplayBook.App.Services;

/// <summary>
/// Signs the catalog client's requests in to the servers that need it, with the credentials saved on the server's
/// profile (<see cref="OpdsServer.Username"/>/<see cref="OpdsServer.Password"/>, or <see cref="OpdsServer.ApiKey"/>).
/// Feeds, covers and book downloads all go through it, matched to a server by origin.
/// </summary>
/// <remarks>
/// A user name and password answer the server's challenge, Basic or Digest (Calibre asks for Digest over plain HTTP),
/// done here rather than left to the platform's HTTP handler so it behaves the same on every platform. The first request
/// to a server is sent bare and answered after its 401; the challenge is then kept per origin and answered up front on
/// later requests, a Digest nonce reused with a rising count until the server issues a new one. A request is answered
/// at most once: a second 401 means the credentials are wrong, and goes back to the caller.
/// </remarks>
sealed partial class OpdsAuthenticationHandler(IOpdsServerRepository servers) : DelegatingHandler
{
	readonly ConcurrentDictionary<string, KnownChallenge> challenges = new(StringComparer.OrdinalIgnoreCase);

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		if (request.RequestUri is not { IsAbsoluteUri: true } uri || servers.FindByOrigin(uri) is not { HasCredentials: true } server)
		{
			return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
		}

		if (string.IsNullOrWhiteSpace(server.Username))
		{
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.ApiKey);
			return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
		}

		string origin = uri.GetLeftPart(UriPartial.Authority);
		if (challenges.TryGetValue(origin, out KnownChallenge? known))
		{
			request.Headers.Authorization = Answer(known, server, request);
		}

		HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
		if (response.StatusCode != HttpStatusCode.Unauthorized ||
			HttpAuthentication.ParseChallenge(response.Headers.WwwAuthenticate) is not { } challenge)
		{
			return response;
		}

		// The same nonce again (a request answered with it arrived after a later one, say) keeps its count: a count
		// is never sent twice with a nonce, as the server would take it for a replay.
		KnownChallenge fresh = challenges.AddOrUpdate(
			origin,
			_ => new KnownChallenge(challenge),
			(_, current) => current.Challenge.Scheme == challenge.Scheme && current.Challenge["nonce"] == challenge["nonce"]
				? current
				: new KnownChallenge(challenge));
		response.Dispose();

		HttpRequestMessage retry = CloneWithoutContent(request);
		retry.Headers.Authorization = Answer(fresh, server, retry);
		return await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
	}

	static AuthenticationHeaderValue Answer(KnownChallenge known, OpdsServer server, HttpRequestMessage request)
	{
		string userName = server.Username ?? string.Empty;
		string password = server.Password ?? string.Empty;
		return known.Challenge.Scheme == AuthenticationChallenge.Basic
			? HttpAuthentication.Basic(userName, password)
			: HttpAuthentication.Digest(
				known.Challenge,
				userName,
				password,
				request.Method.Method,
				request.RequestUri!.PathAndQuery,
				known.NextNonceCount(),
				HttpAuthentication.NewClientNonce());
	}

	// A request can't be sent twice. Catalog requests are all GETs, so there's no content to copy.
	static HttpRequestMessage CloneWithoutContent(HttpRequestMessage request)
	{
		HttpRequestMessage clone = new(request.Method, request.RequestUri)
		{
			Version = request.Version,
			VersionPolicy = request.VersionPolicy
		};
		foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
		{
			clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
		}

		return clone;
	}

	sealed class KnownChallenge(AuthenticationChallenge challenge)
	{
		int nonceCount;

		public AuthenticationChallenge Challenge { get; } = challenge;

		public int NextNonceCount() => Interlocked.Increment(ref nonceCount);
	}
}
