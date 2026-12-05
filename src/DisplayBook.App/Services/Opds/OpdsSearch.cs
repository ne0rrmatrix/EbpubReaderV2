using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DisplayBook.App.Services;

/// <summary>
/// Builds the URL of a catalog search from the feed's <c>rel="search"</c> link. OPDS describes search with
/// OpenSearch: the link is either a URL template, such as Calibre's <c>/opds/search/{searchTerms}?library_id=…</c>,
/// or an OpenSearch description document whose <c>Url</c> element holds the template.
/// </summary>
static partial class OpdsSearch
{
	public const string DescriptionMediaType = "application/opensearchdescription+xml";
	const string searchTermsParameter = "searchTerms";
	const string atomMediaType = "application/atom+xml";
	const string urlElement = "Url";
	const string templateAttribute = "template";
	const string typeAttribute = "type";

	// A template parameter: {name} or {name?} (optional), possibly prefixed ({atom:author?}). Matched with its
	// braces percent-encoded too, as a URL that has been through escaping carries them.
	[GeneratedRegex(@"(?:\{|%7B)(?<name>[^{}%]+?)\??(?:\}|%7D)", RegexOptions.IgnoreCase)]
	private static partial Regex TemplateParameter();

	/// <summary>Whether <paramref name="href"/> is an OpenSearch URL template with a place for the search terms.</summary>
	public static bool IsTemplate(string href) =>
		TemplateParameter().Matches(href).Any(match => IsSearchTerms(match.Groups["name"].Value));

	/// <summary>
	/// Fills an OpenSearch URL template: the search terms go in place of <c>{searchTerms}</c>, and every other
	/// parameter (a page number or a count, which the server then chooses) is left empty.
	/// </summary>
	public static string FillTemplate(string template, string query) =>
		TemplateParameter().Replace(template, match =>
			IsSearchTerms(match.Groups["name"].Value) ? Uri.EscapeDataString(query) : string.Empty);

	/// <summary>
	/// The search URL template in an OpenSearch description document, resolved against the document's own URL:
	/// the one for Atom (OPDS) results when there's a choice. <see langword="null"/> when there isn't one.
	/// </summary>
	public static string? FindTemplate(byte[] description, string descriptionUrl)
	{
		XElement root;
		try
		{
			using MemoryStream stream = new(description);
			root = XElement.Load(stream);
		}
		catch (System.Xml.XmlException)
		{
			return null;
		}

		List<XElement> urls = [.. root.Elements().Where(element => element.Name.LocalName == urlElement && element.Attribute(templateAttribute) is not null)];
		XElement? url = urls.FirstOrDefault(element =>
				element.Attribute(typeAttribute)?.Value.StartsWith(atomMediaType, StringComparison.OrdinalIgnoreCase) == true)
			?? urls.FirstOrDefault();
		string? template = url?.Attribute(templateAttribute)?.Value;
		if (template is null || !IsTemplate(template))
		{
			return null;
		}

		// Uri.ToString keeps the braces as written; FillTemplate would match them percent-encoded too.
		return Uri.TryCreate(new Uri(descriptionUrl), template, out Uri? resolved) ? resolved.ToString() : template;
	}

	/// <summary>For a search link that is neither a template nor a description: the query as a <c>q</c> parameter.</summary>
	public static string AppendQuery(string href, string query)
	{
		char separator = href.Contains('?') ? '&' : '?';
		return $"{href}{separator}q={Uri.EscapeDataString(query)}";
	}

	static bool IsSearchTerms(string name) => string.Equals(name, searchTermsParameter, StringComparison.Ordinal);
}
