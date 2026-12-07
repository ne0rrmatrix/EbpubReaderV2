#if IOS || MACCATALYST
using CoreGraphics;
using DisplayBook.Viewer.Services;
using Foundation;
using Microsoft.Maui.Platform;
using WebKit;

namespace DisplayBook.Viewer.Handlers;

public sealed partial class ReaderWebViewHandler : IDisposable
{
	// The name EpubText.js posts its messages to, as window.webkit.messageHandlers.displayBook.
	const string bridgeMessageHandlerName = "displayBook";

	ReaderContentSchemeHandler? contentSchemeHandler;
	ReaderBridgeMessageHandler? bridgeMessageHandler;
	WKUserContentController? userContentController;

	public void Dispose()
	{
		contentSchemeHandler?.Dispose();
		contentSchemeHandler = null;

		// The content controller keeps a strong reference to its message handlers.
		userContentController?.RemoveScriptMessageHandler(bridgeMessageHandlerName);
		userContentController = null;
		bridgeMessageHandler?.Dispose();
		bridgeMessageHandler = null;
	}

	partial void ConfigurePlatformView(bool isReaderContentHost)
	{
		// WKWebView is configured by ReaderAssetHost after the view is created, so no additional configuration is needed here.
	}

	/// <summary>
	/// Registers a <see cref="ReaderContentSchemeHandler"/> instead of relying on a plain
	/// <c>file://</c> load. WKWebView only grants read access to the folder containing the
	/// loaded page and blocks <c>fetch()</c> to other <c>file://</c> resources, so serving a
	/// publication needs its own scheme regardless of whether the content is disk- or
	/// memory-backed.
	/// </summary>
	protected override WKWebView CreatePlatformView()
	{
		WKWebViewConfiguration configuration = MauiWKWebView.CreateConfiguration();
		contentSchemeHandler = new ReaderContentSchemeHandler();
		configuration.SetUrlSchemeHandler(contentSchemeHandler, ReaderAssetHost.AppleContentScheme);

		// Registered here, with the configuration, so the reader shell has its message channel
		// from the moment it loads.
		bridgeMessageHandler = new ReaderBridgeMessageHandler();
		userContentController = configuration.UserContentController;
		userContentController.AddScriptMessageHandler(bridgeMessageHandler, bridgeMessageHandlerName);

		MauiWKWebView webView = new(CGRect.Empty, this, configuration);
#if DEBUG
		// Lets Safari's Web Inspector (Develop menu, on a Mac) open the reader in a Debug build.
		if (OperatingSystem.IsIOSVersionAtLeast(16, 4) || OperatingSystem.IsMacCatalystVersionAtLeast(16, 4))
		{
			webView.Inspectable = true;
		}
#endif
		return webView;
	}

	/// <summary>
	/// Points this handler's scheme handler at the currently-open book. Called from
	/// <c>ReaderAssetHost.ios.cs</c>/<c>.maccatalyst.cs</c>'s <c>ConfigurePlatformWebViewAsync</c>
	/// each time <c>LoadPublicationAsync</c> runs, before the WebView navigates to the viewer URI.
	/// </summary>
	internal void SetPublicationSource(EpubArchive publicationSource)
	{
		ReaderContentSchemeHandler handler = contentSchemeHandler
			?? throw new InvalidOperationException("The Apple reader WebView has no content scheme handler yet.");
		handler.PublicationSource = publicationSource;
	}

	/// <summary>
	/// Points the WebView's script message handler at the reader that should get its messages.
	/// Called from <c>ConfigurePlatformWebViewAsync</c> alongside <see cref="SetPublicationSource"/>.
	/// </summary>
	internal void SetBridgeMessageHandler(Func<string, Task>? messageHandler)
	{
		ReaderBridgeMessageHandler handler = bridgeMessageHandler
			?? throw new InvalidOperationException("The Apple reader WebView has no script message handler yet.");
		handler.MessageHandler = messageHandler;
	}

	/// <summary>
	/// Receives what EpubText.js posts to <c>window.webkit.messageHandlers.displayBook</c>. WebKit
	/// calls it on the main thread, once for each message and in the order they were posted.
	/// </summary>
	sealed class ReaderBridgeMessageHandler : NSObject, IWKScriptMessageHandler
	{
		public Func<string, Task>? MessageHandler { get; set; }

		public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
		{
			// EpubReaderView's handler reports its own failures, so there's nothing to observe here.
			if (MessageHandler is { } messageHandler && message.Body is NSString body)
			{
				_ = messageHandler(body.ToString());
			}
		}
	}

	sealed class ReaderContentSchemeHandler : NSObject, IWKUrlSchemeHandler
	{
		public EpubArchive? PublicationSource { get; set; }

		public void StartUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
		{
			NSUrl? requestUrl = urlSchemeTask.Request.Url;
			string requestedPath = Uri.UnescapeDataString(requestUrl?.Path ?? string.Empty).TrimStart('/');
			EpubArchive? publicationSource = PublicationSource;

			if (requestUrl is null || publicationSource is null ||
				!ReaderAssetHost.TryGetResourceBytes(publicationSource, requestedPath, out byte[] data))
			{
				urlSchemeTask.DidFailWithError(new NSError(new NSString("DisplayBookReaderContent"), 404));
				return;
			}

			try
			{
				string mimeType = ReaderAssetHost.MimeTypesByExtension.TryGetValue(Path.GetExtension(requestedPath), out string? type)
					? type
					: "application/octet-stream";

				// fetch() reports response.status/ok from an HTTP-style response. A plain
				// NSUrlResponse has no status code, which WebKit surfaces to fetch() as status 0
				// (treated as a failed load), even though <script>/<link> tag loads succeed with it.
				NSMutableDictionary<NSString, NSString> headers = new()
				{
					[(NSString)"Content-Type"] = (NSString)mimeType,
					[(NSString)"Content-Length"] = (NSString)data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
				};
				using NSHttpUrlResponse response = new(requestUrl, 200, "HTTP/1.1", headers);
				urlSchemeTask.DidReceiveResponse(response);
				urlSchemeTask.DidReceiveData(NSData.FromArray(data));
				urlSchemeTask.DidFinish();
			}
			catch (Exception)
			{
				urlSchemeTask.DidFailWithError(new NSError(new NSString("DisplayBookReaderContent"), 500));
			}
		}

		public void StopUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
		{
		}
	}
}
#endif
