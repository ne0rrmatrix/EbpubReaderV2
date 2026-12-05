using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace DisplayBook.App.Services;

/// <summary>A server's request for credentials: the scheme it asked for and the challenge's parameters.</summary>
sealed record AuthenticationChallenge(string Scheme, IReadOnlyDictionary<string, string> Parameters)
{
	public const string Basic = "Basic";
	public const string Digest = "Digest";

	public string? this[string name] => Parameters.TryGetValue(name, out string? value) ? value : null;
}

/// <summary>
/// HTTP authentication for OPDS servers that ask for a user name and password: Basic (RFC 7617) and Digest (RFC 7616,
/// MD5 and SHA-256, with or without -sess, qop=auth). Calibre's content server uses Digest over plain HTTP and Basic over
/// HTTPS, which is why both are needed. Pure functions; <see cref="OpdsAuthenticationHandler"/> uses them per request.
/// </summary>
static class HttpAuthentication
{
	/// <summary>The challenge to answer from a 401's WWW-Authenticate headers: Digest when offered, else Basic.</summary>
	public static AuthenticationChallenge? ParseChallenge(IEnumerable<AuthenticationHeaderValue> challenges)
	{
		AuthenticationChallenge? basic = null;
		foreach (AuthenticationHeaderValue challenge in challenges)
		{
			if (string.Equals(challenge.Scheme, AuthenticationChallenge.Digest, StringComparison.OrdinalIgnoreCase))
			{
				AuthenticationChallenge digest = new(AuthenticationChallenge.Digest, ParseParameters(challenge.Parameter));
				if (digest["nonce"] is not null && IsSupportedAlgorithm(digest["algorithm"]))
				{
					return digest;
				}
			}
			else if (string.Equals(challenge.Scheme, AuthenticationChallenge.Basic, StringComparison.OrdinalIgnoreCase))
			{
				basic ??= new AuthenticationChallenge(AuthenticationChallenge.Basic, ParseParameters(challenge.Parameter));
			}
		}

		return basic;
	}

	public static AuthenticationHeaderValue Basic(string userName, string password) =>
		new(AuthenticationChallenge.Basic, Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}")));

	/// <summary>
	/// The Authorization header answering a Digest challenge for one request. <paramref name="requestTarget"/> is the
	/// request's path and query; <paramref name="nonceCount"/> counts the requests made with this nonce, from 1.
	/// </summary>
	public static AuthenticationHeaderValue Digest(
		AuthenticationChallenge challenge,
		string userName,
		string password,
		string method,
		string requestTarget,
		int nonceCount,
		string clientNonce)
	{
		string realm = challenge["realm"] ?? string.Empty;
		string nonce = challenge["nonce"] ?? string.Empty;
		string algorithm = challenge["algorithm"] ?? "MD5";
		bool session = algorithm.EndsWith("-sess", StringComparison.OrdinalIgnoreCase);
		string qop = ChooseQop(challenge["qop"]);
		string nc = nonceCount.ToString("x8", CultureInfo.InvariantCulture);

		string ha1 = Hash(algorithm, $"{userName}:{realm}:{password}");
		if (session)
		{
			ha1 = Hash(algorithm, $"{ha1}:{nonce}:{clientNonce}");
		}

		string ha2 = Hash(algorithm, $"{method}:{requestTarget}");
		string response = qop.Length == 0
			? Hash(algorithm, $"{ha1}:{nonce}:{ha2}")
			: Hash(algorithm, $"{ha1}:{nonce}:{nc}:{clientNonce}:{qop}:{ha2}");

		StringBuilder header = new();
		header.Append(CultureInfo.InvariantCulture, $"username=\"{Escape(userName)}\", realm=\"{Escape(realm)}\", nonce=\"{Escape(nonce)}\", uri=\"{Escape(requestTarget)}\"");
		if (challenge["algorithm"] is { } named)
		{
			header.Append(CultureInfo.InvariantCulture, $", algorithm={named}");
		}

		header.Append(CultureInfo.InvariantCulture, $", response=\"{response}\"");
		if (qop.Length > 0)
		{
			header.Append(CultureInfo.InvariantCulture, $", qop={qop}, nc={nc}, cnonce=\"{Escape(clientNonce)}\"");
		}

		if (challenge["opaque"] is { } opaque)
		{
			header.Append(CultureInfo.InvariantCulture, $", opaque=\"{Escape(opaque)}\"");
		}

		return new AuthenticationHeaderValue(AuthenticationChallenge.Digest, header.ToString());
	}

	/// <summary>A fresh client nonce for a Digest response.</summary>
	public static string NewClientNonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

	static bool IsSupportedAlgorithm(string? algorithm) =>
		algorithm is null ||
		algorithm.Equals("MD5", StringComparison.OrdinalIgnoreCase) ||
		algorithm.Equals("MD5-sess", StringComparison.OrdinalIgnoreCase) ||
		algorithm.Equals("SHA-256", StringComparison.OrdinalIgnoreCase) ||
		algorithm.Equals("SHA-256-sess", StringComparison.OrdinalIgnoreCase);

	// "auth" when offered; no qop at all for an old RFC 2069 challenge without one. auth-int (hashing the body) isn't
	// supported; it's offered alongside auth by servers that offer it.
	static string ChooseQop(string? offered)
	{
		if (offered is null)
		{
			return string.Empty;
		}

		return offered.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
			.Any(option => option.Equals("auth", StringComparison.OrdinalIgnoreCase))
			? "auth"
			: string.Empty;
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "MD5 is what HTTP Digest authentication specifies, and what Calibre asks for.")]
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S4790:Using weak hashing algorithms is security-sensitive", Justification = "MD5 is what HTTP Digest authentication specifies, and what Calibre asks for.")]
	static string Hash(string algorithm, string value)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(value);
		byte[] hash = algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase)
			? SHA256.HashData(bytes)
			: MD5.HashData(bytes);
		return Convert.ToHexStringLower(hash);
	}

	static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

	// name=value pairs separated by commas, values optionally quoted (with \-escapes inside quotes).
	static Dictionary<string, string> ParseParameters(string? parameter)
	{
		Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
		if (string.IsNullOrEmpty(parameter))
		{
			return result;
		}

		int index = 0;
		while (index < parameter.Length)
		{
			while (index < parameter.Length && (parameter[index] == ',' || char.IsWhiteSpace(parameter[index])))
			{
				index++;
			}

			int equals = parameter.IndexOf('=', index);
			if (equals < 0)
			{
				break;
			}

			string name = parameter[index..equals].Trim();
			index = equals + 1;
			StringBuilder value = new();
			if (index < parameter.Length && parameter[index] == '"')
			{
				index++;
				while (index < parameter.Length && parameter[index] != '"')
				{
					if (parameter[index] == '\\' && index + 1 < parameter.Length)
					{
						index++;
					}

					value.Append(parameter[index]);
					index++;
				}

				index++;
			}
			else
			{
				while (index < parameter.Length && parameter[index] != ',')
				{
					value.Append(parameter[index]);
					index++;
				}
			}

			if (name.Length > 0)
			{
				result[name] = value.ToString().Trim();
			}
		}

		return result;
	}
}
