using System.Net.Http.Headers;
using System.Text;
using DisplayBook.App.Services;
using Xunit;

namespace DisplayBook.Tests;

/// <summary>Tests for <see cref="HttpAuthentication"/>, against the worked examples in the RFCs.</summary>
public class HttpAuthenticationTests
{
	// Headers written with ' for " so they read plainly here.
	static string Q(string value) => value.Replace('\'', '"');

	static AuthenticationChallenge Challenge(params string[] headers) =>
		HttpAuthentication.ParseChallenge(headers.Select(AuthenticationHeaderValue.Parse))
		?? throw new InvalidOperationException("No challenge parsed.");

	static Dictionary<string, string> Fields(AuthenticationHeaderValue header) =>
		header.Parameter!.Split(", ").Select(part => part.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1].Trim('"'));

	// RFC 2617, section 3.5.
	[Fact]
	public void Digest_Rfc2617Example()
	{
		AuthenticationChallenge challenge = Challenge(
			Q("Digest realm='testrealm@host.com', qop='auth,auth-int', nonce='dcd98b7102dd2f0e8b11d0f600bfb0c093', opaque='5ccc069c403ebaf9f0171e9517f40e41'"));

		AuthenticationHeaderValue header = HttpAuthentication.Digest(challenge, "Mufasa", "Circle Of Life", "GET", "/dir/index.html", 1, "0a4f113b");

		Assert.Equal("Digest", header.Scheme);
		Dictionary<string, string> fields = Fields(header);
		Assert.Equal("6629fae49393a05397450978507c4ef1", fields["response"]);
		Assert.Equal(("Mufasa", "testrealm@host.com", "/dir/index.html"), (fields["username"], fields["realm"], fields["uri"]));
		Assert.Equal(("auth", "00000001", "0a4f113b"), (fields["qop"], fields["nc"], fields["cnonce"]));
		Assert.Equal("5ccc069c403ebaf9f0171e9517f40e41", fields["opaque"]);
	}

	// RFC 7616, section 3.9.1, with both of its algorithms.
	[Theory]
	[InlineData("MD5", "8ca523f5e9506fed4657c9700eebdbec")]
	[InlineData("SHA-256", "753927fa0e85d155564e2e272a28d1802ca10daf4496794697cf8db5856cb6c1")]
	public void Digest_Rfc7616Example(string algorithm, string expectedResponse)
	{
		AuthenticationChallenge challenge = Challenge(
			Q($"Digest realm='http-auth@example.org', qop='auth, auth-int', algorithm={algorithm}, nonce='7ypf/xlj9XXwfDPEoM4URrv/xwf94BcCAzFZH4GiTo0v', opaque='FQhe/qaU925kfnzjCev0ciny7QMkPqMAFRtzCUYo5tdS'"));

		AuthenticationHeaderValue header = HttpAuthentication.Digest(
			challenge, "Mufasa", "Circle of Life", "GET", "/dir/index.html", 1, "f2/wE4q74E6zIJEtWaHKaf5wv/H5QzzpXusqGemxURZJ");

		Dictionary<string, string> fields = Fields(header);
		Assert.Equal(expectedResponse, fields["response"]);
		Assert.Equal(algorithm, fields["algorithm"]);
	}

	// A -sess algorithm folds the nonces into HA1; an old challenge with no qop leaves nc and cnonce out.
	[Fact]
	public void Digest_SessionAlgorithmAndNoQop()
	{
		AuthenticationChallenge session = Challenge(Q("Digest realm='r', nonce='n', qop='auth', algorithm=MD5-sess"));
		AuthenticationChallenge legacy = Challenge(Q("Digest realm='r', nonce='n'"));

		string sessionResponse = Fields(HttpAuthentication.Digest(session, "u", "p", "GET", "/x", 1, "c"))["response"];
		Dictionary<string, string> legacyFields = Fields(HttpAuthentication.Digest(legacy, "u", "p", "GET", "/x", 1, "c"));

		Assert.Equal(Md5($"{Md5($"{Md5("u:r:p")}:n:c")}:n:00000001:c:auth:{Md5("GET:/x")}"), sessionResponse);
		Assert.Equal(Md5($"{Md5("u:r:p")}:n:{Md5("GET:/x")}"), legacyFields["response"]);
		Assert.False(legacyFields.ContainsKey("nc") || legacyFields.ContainsKey("cnonce") || legacyFields.ContainsKey("qop"));
	}

	[Fact]
	public void Basic_EncodesTheUserNameAndPassword()
	{
		AuthenticationHeaderValue header = HttpAuthentication.Basic("Aladdin", "open sesame");

		Assert.Equal(("Basic", "QWxhZGRpbjpvcGVuIHNlc2FtZQ=="), (header.Scheme, header.Parameter));
	}

	[Fact]
	public void ParseChallenge_PrefersDigestAndFallsBackToBasic()
	{
		Assert.Equal("Digest", Challenge(Q("Basic realm='calibre'"), Q("Digest realm='calibre', nonce='abc'")).Scheme);
		Assert.Equal("Basic", Challenge(Q("Basic realm='calibre'")).Scheme);
		// A Digest algorithm this doesn't do, offered with Basic: Basic.
		Assert.Equal("Basic", Challenge(Q("Digest realm='x', nonce='n', algorithm=SHA-512-256"), Q("Basic realm='x'")).Scheme);
		Assert.Null(HttpAuthentication.ParseChallenge([AuthenticationHeaderValue.Parse(Q("Bearer realm='api'"))]));
		Assert.Null(HttpAuthentication.ParseChallenge([AuthenticationHeaderValue.Parse(Q("Digest realm='no nonce'"))]));
	}

	[Fact]
	public void ParseChallenge_ReadsQuotedValuesWithCommasAndEscapes()
	{
		AuthenticationChallenge challenge = Challenge("Digest realm=\"Books, \\\"home\\\" server\", nonce=\"a,b\", qop=auth");

		Assert.Equal(@"Books, ""home"" server", challenge["realm"]);
		Assert.Equal("a,b", challenge["nonce"]);
		Assert.Equal("auth", challenge["qop"]);
	}

	[Fact]
	public void NewClientNonce_IsFreshEachTime() =>
		Assert.NotEqual(HttpAuthentication.NewClientNonce(), HttpAuthentication.NewClientNonce());

	static string Md5(string value) =>
#pragma warning disable CA5351 // MD5 is what Digest authentication specifies.
		Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(value)));
#pragma warning restore CA5351
}
