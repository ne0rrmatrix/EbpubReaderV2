using DisplayBook.App.Services.BookMetadata;
using Xunit;

namespace DisplayBook.Tests;

public class BookIdentifiersTests
{
	[Fact]
	public void Classify_ValidIsbn13_ReturnsIsbn13()
	{
		Assert.Equal(BookIdentifierKind.Isbn13, BookIdentifiers.Classify("9780132350884"));
	}

	[Fact]
	public void Classify_Isbn13WithBadChecksum_ReturnsUnknown()
	{
		Assert.Equal(BookIdentifierKind.Unknown, BookIdentifiers.Classify("9780132350885"));
	}

	[Fact]
	public void Classify_ValidIsbn10_ReturnsIsbn10()
	{
		Assert.Equal(BookIdentifierKind.Isbn10, BookIdentifiers.Classify("0132350882"));
	}

	[Fact]
	public void Classify_Isbn10WithBadChecksum_ReturnsUnknown()
	{
		Assert.Equal(BookIdentifierKind.Unknown, BookIdentifiers.Classify("0132350881"));
	}

	[Fact]
	public void Classify_NotAnIsbn_ReturnsUnknown()
	{
		Assert.Equal(BookIdentifierKind.Unknown, BookIdentifiers.Classify("not-an-isbn"));
	}

	[Fact]
	public void Isbn13ToIsbn10_ConvertsCorrectly()
	{
		Assert.Equal("0132350882", BookIdentifiers.Isbn13ToIsbn10("9780132350884"));
	}

	[Fact]
	public void Isbn13ToIsbn10_UnconvertiblePrefix_ReturnsNull()
	{
		Assert.Null(BookIdentifiers.Isbn13ToIsbn10("9750132350884"));
	}

	[Fact]
	public void Isbn13ToIsbn10_NotAnIsbn13_ReturnsNull()
	{
		Assert.Null(BookIdentifiers.Isbn13ToIsbn10("0132350882"));
	}

	[Fact]
	public void Clean_StripsHyphensAndIsbnLabel()
	{
		Assert.Equal("9780132350884", BookIdentifiers.Clean("ISBN 978-0-13-235088-4"));
	}

	[Theory]
	[InlineData("urn:isbn:9780316769488")]
	[InlineData("URN:ISBN:978-0-316-76948-8")]
	[InlineData("ISBN: 9780316769488")]
	[InlineData("isbn:9780316769488")]
	[InlineData("ISBN-13: 978-0-316-76948-8")]
	[InlineData("9780316769488")]
	public void Clean_StripsEveryUsualIsbnPrefix(string input)
	{
		Assert.Equal("9780316769488", BookIdentifiers.Clean(input));
		Assert.Equal(BookIdentifierKind.Isbn13, BookIdentifiers.Classify(BookIdentifiers.Clean(input)));
	}

	[Theory]
	[InlineData("ISBN-10: 0-13-235088-2", "0132350882")]
	[InlineData("urn:isbn:013235088X", "013235088X")]
	public void Clean_StripsIsbn10Prefixes(string input, string expected)
	{
		Assert.Equal(expected, BookIdentifiers.Clean(input));
	}

	// Only an ISBN's prefixes come off: another kind of identifier is left to fail validation as it is.
	[Theory]
	[InlineData("urn:uuid:1234", "urn:uuid:1234")]
	[InlineData("1300000000", "1300000000")]
	public void Clean_LeavesOtherIdentifiersAlone(string input, string expected)
	{
		Assert.Equal(expected, BookIdentifiers.Clean(input));
	}

	[Theory]
	[InlineData(null, "")]
	[InlineData("   ", "")]
	public void Clean_NullOrWhitespace_IsEmpty(string? input, string expected)
	{
		Assert.Equal(expected, BookIdentifiers.Clean(input));
	}
}