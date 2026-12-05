using System.Net;
using System.Text;
using DisplayBook.App.Models;
using DisplayBook.App.Services;
using Xunit;

namespace DisplayBook.Tests;

/// <summary>Tests for <see cref="OpdsSearch"/> and <see cref="OpdsParserService.GetSearchUrlAsync"/>.</summary>
public class OpdsSearchTests
{
	// What Calibre's content server puts in every feed, resolved against the feed's URL.
	const string calibreTemplate = "http://calibre.local:8080/opds/search/{searchTerms}?library_id=Calibre_Library";

	[Fact]
	public void FillTemplate_PutsTheEscapedTermsWhereTheTemplateSays()
	{
		Assert.Equal(
			"http://calibre.local:8080/opds/search/Unbound%20Mage%20%26%20more?library_id=Calibre_Library",
			OpdsSearch.FillTemplate(calibreTemplate, "Unbound Mage & more"));
	}

	[Fact]
	public void FillTemplate_LeavesOtherParametersEmpty()
	{
		Assert.Equal(
			"https://books.example/search?query=dune&page=&count=&author=",
			OpdsSearch.FillTemplate("https://books.example/search?query={searchTerms}&page={startPage?}&count={count}&author={atom:author?}", "dune"));
	}

	[Fact]
	public void FillTemplate_MatchesPercentEncodedBraces()
	{
		Assert.Equal(
			"http://calibre.local:8080/opds/search/dune?library_id=Calibre_Library",
			OpdsSearch.FillTemplate("http://calibre.local:8080/opds/search/%7BsearchTerms%7D?library_id=Calibre_Library", "dune"));
	}

	[Theory]
	[InlineData(calibreTemplate, true)]
	[InlineData("http://calibre.local:8080/opds/search/%7bsearchTerms%7d", true)]
	[InlineData("https://books.example/search?page={startPage?}", false)]
	[InlineData("https://books.example/opensearch.xml", false)]
	public void IsTemplate_NeedsAPlaceForTheSearchTerms(string href, bool expected)
	{
		Assert.Equal(expected, OpdsSearch.IsTemplate(href));
	}

	[Fact]
	public void AppendQuery_AddsAQParameter()
	{
		Assert.Equal("https://books.example/search?q=the%20dune", OpdsSearch.AppendQuery("https://books.example/search", "the dune"));
		Assert.Equal("https://books.example/search?lib=1&q=dune", OpdsSearch.AppendQuery("https://books.example/search?lib=1", "dune"));
	}

	[Fact]
	public void FindTemplate_PrefersTheAtomUrlAndResolvesItAgainstTheDescription()
	{
		byte[] description = Encoding.UTF8.GetBytes("""
			<OpenSearchDescription xmlns="http://a9.com/-/spec/opensearch/1.1/">
			  <ShortName>Books</ShortName>
			  <Url type="text/html" template="https://books.example/web/search?q={searchTerms}"/>
			  <Url type="application/atom+xml;profile=opds-catalog;kind=acquisition" template="/opds/search?query={searchTerms}"/>
			</OpenSearchDescription>
			""");

		Assert.Equal(
			"https://books.example/opds/search?query={searchTerms}",
			OpdsSearch.FindTemplate(description, "https://books.example/opds/opensearch.xml"));
	}

	[Fact]
	public void FindTemplate_IsNullWithoutAUsableTemplate()
	{
		Assert.Null(OpdsSearch.FindTemplate(Encoding.UTF8.GetBytes("<OpenSearchDescription><Url type=\"application/atom+xml\" template=\"/opds/all\"/></OpenSearchDescription>"), "https://books.example/os.xml"));
		Assert.Null(OpdsSearch.FindTemplate(Encoding.UTF8.GetBytes("not xml"), "https://books.example/os.xml"));
	}

	[Fact]
	public async Task GetSearchUrlAsync_FillsATemplateLinkWithoutAnyRequest()
	{
		StubHandler handler = new(_ => throw new InvalidOperationException("no request expected"));
		OpdsParserService parser = new(new HttpClient(handler));

		string url = await parser.GetSearchUrlAsync(new Link { Rel = Link.RelSearch, Type = "application/atom+xml", Href = calibreTemplate }, "dune");

		Assert.Equal("http://calibre.local:8080/opds/search/dune?library_id=Calibre_Library", url);
	}

	[Fact]
	public async Task GetSearchUrlAsync_ReadsTheTemplateFromADescriptionDocument()
	{
		StubHandler handler = new(request => request.RequestUri!.AbsoluteUri == "https://books.example/opds/opensearch.xml"
			? new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent("""<OpenSearchDescription xmlns="http://a9.com/-/spec/opensearch/1.1/"><Url type="application/atom+xml" template="/opds/search/{searchTerms}"/></OpenSearchDescription>""")
			}
			: new HttpResponseMessage(HttpStatusCode.NotFound));
		OpdsParserService parser = new(new HttpClient(handler));

		string url = await parser.GetSearchUrlAsync(
			new Link { Rel = Link.RelSearch, Type = OpdsSearch.DescriptionMediaType, Href = "https://books.example/opds/opensearch.xml" },
			"dune");

		Assert.Equal("https://books.example/opds/search/dune", url);
	}

	[Fact]
	public async Task GetSearchUrlAsync_ExplainsADescriptionWithoutATemplate()
	{
		StubHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<OpenSearchDescription/>") });
		OpdsParserService parser = new(new HttpClient(handler));

		OpdsFeedException error = await Assert.ThrowsAsync<OpdsFeedException>(() => parser.GetSearchUrlAsync(
			new Link { Rel = Link.RelSearch, Type = OpdsSearch.DescriptionMediaType, Href = "https://books.example/os.xml" },
			"dune"));

		Assert.Contains("https://books.example/os.xml", error.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task GetSearchUrlAsync_AddsAQParameterToAPlainLink()
	{
		OpdsParserService parser = new(new HttpClient(new StubHandler(_ => throw new InvalidOperationException("no request expected"))));

		string url = await parser.GetSearchUrlAsync(new Link { Rel = Link.RelSearch, Type = "application/atom+xml", Href = "https://books.example/search" }, "dune");

		Assert.Equal("https://books.example/search?q=dune", url);
	}

	sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			Task.FromResult(respond(request));
	}
}
