using DisplayBook.App.Interfaces;
using DisplayBook.App.Services.Opds;

namespace DisplayBook.App.Services;

/// <summary>
/// The image source for a catalog cover. A server that needs a sign-in protects its covers too, and MAUI's own image
/// loader can't sign in, so those covers load through the catalog client (and <see cref="OpdsAuthenticationHandler"/>).
/// Every other cover loads as before, through MAUI's loader and its cache.
/// </summary>
public sealed partial class OpdsCoverImages(IOpdsServerRepository servers, IHttpClientFactory clients)
{
	public ImageSource? For(string? url)
	{
		if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
		{
			return null;
		}

		if (servers.FindByOrigin(uri) is not { HasCredentials: true })
		{
			return ImageSource.FromUri(uri);
		}

		return ImageSource.FromStream(cancellationToken =>
			clients.CreateClient(OpdsConstants.HttpClientName).GetStreamAsync(uri, cancellationToken));
	}
}
