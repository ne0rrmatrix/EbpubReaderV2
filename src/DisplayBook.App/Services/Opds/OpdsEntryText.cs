using System.Net;
using System.Text.RegularExpressions;
using DisplayBook.App.Models;

namespace DisplayBook.App.Services;

/// <summary>
/// The short description of a catalog entry, as one line of plain text.
/// </summary>
static partial class OpdsEntryText
{
	/// <summary>
	/// The entry's <c>&lt;summary&gt;</c>, or else its <c>&lt;content&gt;</c>, which is where
	/// Calibre puts a folder's description ("Books sorted by author"). HTML content
	/// (<c>type="html"</c>, escaped markup) has its tags taken out and entities decoded; text
	/// and XHTML content are already text once parsed. Runs of whitespace become one space.
	/// </summary>
	public static string Describe(OpdsEntry entry)
	{
		ArgumentNullException.ThrowIfNull(entry);

		if (!string.IsNullOrWhiteSpace(entry.Summary))
		{
			return Collapse(entry.Summary);
		}

		if (string.IsNullOrWhiteSpace(entry.Content))
		{
			return string.Empty;
		}

		bool isHtml = entry.ExtendedMetadata.TryGetValue(OpdsParserService.ContentTypeMetadataKey, out object? type)
			&& string.Equals(type as string, "html", StringComparison.OrdinalIgnoreCase);

		return Collapse(isHtml ? WebUtility.HtmlDecode(Tag().Replace(entry.Content, " ")) : entry.Content);
	}

	static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

	[GeneratedRegex("<[^>]*>")]
	private static partial Regex Tag();

	[GeneratedRegex(@"\s+")]
	private static partial Regex Whitespace();
}
