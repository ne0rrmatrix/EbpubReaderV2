using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DisplayBook.DeviceTests.Support;

/// <summary>
/// Puts <see cref="FakeCalibre"/> behind a sign-in, as Calibre's content server does with "Require a user name and
/// password": every request to it without a valid <c>Authorization</c> header gets a 401 and a challenge. Checks each
/// answer on its own terms (it doesn't use the app's code to do so): a Digest answer's hash, its nonce, its count, which
/// mustn't repeat, and the request it names.
/// </summary>
sealed partial class FakeSignIn
{
	public const string UserName = "reader";
	public const string Password = "pass: wörd";
	public const string Realm = "calibre";

	readonly string scheme;
	readonly string? apiKey;
	readonly Lock gate = new();
	readonly List<string> accepted = [];
	string nonce = NewNonce();
	readonly HashSet<int> usedCounts = [];
	int challenges;

	FakeSignIn(string scheme, string? apiKey = null)
	{
		this.scheme = scheme;
		this.apiKey = apiKey;
		FakeNetwork.Opds.On(
			request => request.RequestUri?.Host == "calibre.test" && !Accepts(request),
			_ => Challenge());
	}

	/// <summary>Asks for Digest, as Calibre does over plain HTTP.</summary>
	public static FakeSignIn Digest() => new("Digest");

	public static FakeSignIn Basic() => new("Basic");

	/// <summary>Takes only this API key, as a bearer token.</summary>
	public static FakeSignIn Bearer(string key) => new("Bearer", key);

	/// <summary>How many 401s the server has sent.</summary>
	public int Challenges
	{
		get
		{
			lock (gate)
			{
				return challenges;
			}
		}
	}

	/// <summary>The paths and queries of the requests the server let through.</summary>
	public IReadOnlyList<string> Accepted
	{
		get
		{
			lock (gate)
			{
				return [.. accepted];
			}
		}
	}

	/// <summary>Issues a new nonce, as a server does when the old one expires: answers to the old one are refused.</summary>
	public void ExpireNonce()
	{
		lock (gate)
		{
			nonce = NewNonce();
			usedCounts.Clear();
		}
	}

	bool Accepts(HttpRequestMessage request)
	{
		AuthenticationHeaderValue? answer = request.Headers.Authorization;
		lock (gate)
		{
			bool ok = answer is not null && answer.Scheme == scheme && scheme switch
			{
				"Basic" => answer.Parameter == Convert.ToBase64String(Encoding.UTF8.GetBytes($"{UserName}:{Password}")),
				"Bearer" => answer.Parameter == apiKey,
				_ => AcceptsDigest(answer.Parameter ?? string.Empty, request)
			};
			if (ok)
			{
				accepted.Add(request.RequestUri!.PathAndQuery);
			}

			return ok;
		}
	}

	bool AcceptsDigest(string answer, HttpRequestMessage request)
	{
		Dictionary<string, string> fields = DigestField().Matches(answer).ToDictionary(
			match => match.Groups["name"].Value,
			match => match.Groups["quoted"].Success ? match.Groups["quoted"].Value.Replace("\\\"", "\"") : match.Groups["token"].Value);
		if (!fields.TryGetValue("nonce", out string? answeredNonce) || answeredNonce != nonce ||
			!fields.TryGetValue("nc", out string? nc) || !int.TryParse(nc, System.Globalization.NumberStyles.HexNumber, null, out int count) ||
			usedCounts.Contains(count) || fields.GetValueOrDefault("uri") != request.RequestUri!.PathAndQuery ||
			fields.GetValueOrDefault("username") != UserName || fields.GetValueOrDefault("realm") != Realm ||
			fields.GetValueOrDefault("qop") != "auth" || !fields.TryGetValue("cnonce", out string? clientNonce))
		{
			return false;
		}

		string expected = Md5($"{Md5($"{UserName}:{Realm}:{Password}")}:{nonce}:{nc}:{clientNonce}:auth:{Md5($"{request.Method.Method}:{fields["uri"]}")}");
		if (fields.GetValueOrDefault("response") != expected)
		{
			return false;
		}

		usedCounts.Add(count);
		return true;
	}

	HttpResponseMessage Challenge()
	{
		HttpResponseMessage response = FakeServer.Text(HttpStatusCode.Unauthorized, "Sign in first", "text/plain");
		lock (gate)
		{
			challenges++;
			response.Headers.WwwAuthenticate.Add(scheme switch
			{
				"Digest" => AuthenticationHeaderValue.Parse($"Digest realm=\"{Realm}\", nonce=\"{nonce}\", qop=\"auth\", algorithm=MD5"),
				"Basic" => AuthenticationHeaderValue.Parse($"Basic realm=\"{Realm}\""),
				_ => AuthenticationHeaderValue.Parse($"Bearer realm=\"{Realm}\"")
			});
		}

		return response;
	}

	static string NewNonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

#pragma warning disable CA5351 // MD5 is what Digest authentication specifies.
	static string Md5(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));
#pragma warning restore CA5351

	[GeneratedRegex("""(?<name>[a-z]+)=(?:"(?<quoted>(?:[^"\\]|\\.)*)"|(?<token>[^,\s]+))""")]
	private static partial Regex DigestField();
}
