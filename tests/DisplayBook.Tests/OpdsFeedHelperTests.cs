using DisplayBook.App.Models;
using Xunit;

namespace DisplayBook.Tests;

/// <summary>
/// Model-helper tests for <see cref="OpdsFeed"/> link lookups and the remaining
/// <see cref="Link"/> classification edges (blank relation, acquisition relations) that the
/// parser-level tests do not exercise directly.
/// </summary>
public class OpdsFeedHelperTests
{
	static Link MakeLink(string? rel, string href = "http://calibre.local:8080/x") => new() { Rel = rel, Href = href };

	[Fact]
	public void GetLinks_ReturnsTheMatchingRelation()
	{
		OpdsFeed feed = new()
		{
			Links =
			[
				MakeLink(Link.RelSelf, "http://calibre.local:8080/"),
				MakeLink("prev", "http://calibre.local:8080/?page=0"),
				MakeLink(Link.RelNext, "http://calibre.local:8080/?page=2"),
				MakeLink("up", "http://calibre.local:8080/../"),
				MakeLink(Link.RelSearch, "http://calibre.local:8080/search"),
				MakeLink("http://opds-spec.org/acquisition", "http://calibre.local:8080/book")
			]
		};

		Assert.Equal("http://calibre.local:8080/?page=2", feed.GetNextLink()?.Href);
		Assert.Equal("http://calibre.local:8080/search", feed.GetSearchLink()?.Href);
	}

	[Fact]
	public void GetLinks_MissingRelation_ReturnsNull()
	{
		OpdsFeed feed = new() { Links = [MakeLink(Link.RelSelf)] };

		Assert.Null(feed.GetNextLink());
		Assert.Null(feed.GetSearchLink());
	}

	[Theory]
	[InlineData("  ")]
	[InlineData("\t")]
	[InlineData(null)]
	public void Link_BlankRelation_IsAcquisitionAndNotNavigation(string? rel)
	{
		Link link = new() { Rel = rel };

		Assert.True(link.IsAcquisition());
		Assert.False(link.IsNavigation());
	}

	[Theory]
	[InlineData("http://opds-spec.org/acquisition", true)]
	[InlineData("http://opds-spec.org/sale", true)]
	[InlineData("http://opds-spec.org/sample", true)]
	[InlineData("self", true)]
	[InlineData("next", false)]
	[InlineData("search", false)]
	[InlineData("up", false)]
	public void Link_RelationClassification(string rel, bool expectedAcquisition)
	{
		Link link = new() { Rel = rel };

		Assert.Equal(expectedAcquisition, link.IsAcquisition());
		Assert.Equal(!expectedAcquisition, link.IsNavigation());
	}
}