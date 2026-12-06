using DisplayBook.App.Models;
using DisplayBook.App.Services;
using Xunit;

namespace DisplayBook.Tests;

public class OpdsEntryTextTests
{
	static OpdsEntry Entry(string? summary = null, string? content = null, string? contentType = null)
	{
		OpdsEntry entry = new() { Summary = summary, Content = content };
		if (contentType is not null)
		{
			entry.ExtendedMetadata["contentType"] = contentType;
		}

		return entry;
	}

	[Fact]
	public void Describe_PrefersTheSummary()
	{
		Assert.Equal("Books sorted by date", OpdsEntryText.Describe(Entry("  Books sorted\n by date ", "Ignored", "text")));
	}

	// Calibre's folders: <content type="text">97 books</content>, no <summary>.
	[Theory]
	[InlineData(null)]
	[InlineData("   ")]
	public void Describe_NoSummary_UsesTheContent(string? summary)
	{
		Assert.Equal("97 books", OpdsEntryText.Describe(Entry(summary, " 97\tbooks ", "text")));
	}

	[Fact]
	public void Describe_HtmlContent_IsPlainText()
	{
		Assert.Equal(
			"Fantasy & sword-and-sorcery by Michael Moorcock",
			OpdsEntryText.Describe(Entry(content: "<p>Fantasy &amp; sword-and-sorcery</p><p>by <b>Michael Moorcock</b></p>", contentType: "HTML")));
	}

	// Plain text that happens to contain angle brackets isn't markup.
	[Theory]
	[InlineData("text")]
	[InlineData(null)]
	public void Describe_TextContent_KeepsAngleBrackets(string? contentType)
	{
		Assert.Equal("a <b> c &amp; d", OpdsEntryText.Describe(Entry(content: "a <b> c &amp; d", contentType: contentType)));
	}

	[Fact]
	public void Describe_NothingToShow_IsEmpty()
	{
		Assert.Equal(string.Empty, OpdsEntryText.Describe(Entry(content: " \n ")));
	}

	[Fact]
	public void Describe_FromTheParsedFeed_UsesItsContentType()
	{
		const string feed = """
			<feed xmlns="http://www.w3.org/2005/Atom">
			  <id>calibre:authors</id>
			  <title>By Authors</title>
			  <entry>
			    <id>calibre:author:1</id>
			    <title>Michael Moorcock</title>
			    <content type="html">&lt;i&gt;12&lt;/i&gt; books</content>
			  </entry>
			</feed>
			""";

		OpdsFeed? parsed = OpdsParserService.ParseFeedFromBytes(System.Text.Encoding.UTF8.GetBytes(feed), "http://calibre.local/opds/authors");

		OpdsEntry entry = Assert.Single(Assert.IsType<OpdsFeed>(parsed).Entries);

		Assert.Equal("12 books", OpdsEntryText.Describe(entry));
	}
}
