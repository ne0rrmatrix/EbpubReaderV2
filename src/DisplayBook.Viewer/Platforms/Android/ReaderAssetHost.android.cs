using Android.Webkit;
using AndroidX.WebKit;

namespace DisplayBook.Viewer.Services;

public sealed partial class ReaderAssetHost
{
	const string assetHost = "https://appassets.androidplatform.net/content/";

	// The object EpubText.js posts its messages to, as window.displayBookBridge, and the only
	// origin it's given to: the one the reader is served from.
	const string bridgeObjectName = "displayBookBridge";
	const string bridgeOrigin = "https://appassets.androidplatform.net";

	private static partial Task ConfigurePlatformWebViewAsync(
		Microsoft.Maui.Controls.WebView webView,
		EpubArchive publicationSource,
		Func<string, Task>? navigationHandler,
		Func<string, Task>? bridgeMessageHandler,
		Action<string>? dictionaryLookupRequested,
		CancellationToken cancellationToken)
	{
		if (webView.Handler?.PlatformView is not DisplayBook.Viewer.Handlers.ReaderSelectionWebView nativeWebView)
		{
			throw new InvalidOperationException("The Android reader WebView is not ready for local content hosting.");
		}

		nativeWebView.LookupRequestedHandler = dictionaryLookupRequested;
		nativeWebView.BridgeMessageHandler = bridgeMessageHandler;
		AddBridgeMessageListener(nativeWebView);

		WebViewAssetLoader.Builder assetLoaderBuilder = new();
		assetLoaderBuilder.AddPathHandler("/content/", new InMemoryPathHandler(publicationSource));
		WebViewAssetLoader assetLoader = assetLoaderBuilder.Build() ?? throw new InvalidOperationException("Android could not create the reader asset loader.");
		WebSettings settings = nativeWebView.Settings ?? throw new InvalidOperationException("The Android reader WebView has no settings.");
		settings.JavaScriptEnabled = true;
		nativeWebView.SetWebViewClient(new ReaderAssetWebViewClient(assetLoader, navigationHandler));
		cancellationToken.ThrowIfCancellationRequested();
		return Task.CompletedTask;
	}

	/// <summary>
	/// Gives the reader its message channel. A web message listener only reaches pages loaded
	/// after it's added, so this runs before the reader shell's first load (EpubReaderView
	/// initializes the host before loading the shell). Where the WebView is too old to have
	/// listeners, EpubText.js falls back to bridge navigations, which
	/// <see cref="ReaderAssetWebViewClient"/> still handles.
	/// </summary>
	static void AddBridgeMessageListener(DisplayBook.Viewer.Handlers.ReaderSelectionWebView nativeWebView)
	{
		if (nativeWebView.HasBridgeMessageListener || !WebViewFeature.IsFeatureSupported(WebViewFeature.WebMessageListener))
		{
			return;
		}

		WebViewCompat.AddWebMessageListener(nativeWebView, bridgeObjectName, [bridgeOrigin], new BridgeMessageListener());
		nativeWebView.HasBridgeMessageListener = true;
	}

	private static partial Uri CreateViewerUri(string opfRelativePath)
	{
		string opf = CreateOpfQuery(opfRelativePath);
		return new Uri($"{assetHost}DisplayBookViewer/index.html?opf={opf}&bridge=displaybook%3A%2F%2Fbridge", UriKind.Absolute);
	}

	private static partial Uri CreateShellUri()
	{
		return new Uri($"{assetHost}DisplayBookViewer/index.html?bridge=displaybook%3A%2F%2Fbridge", UriKind.Absolute);
	}

	/// <summary>
	/// Replaces <c>WebViewAssetLoader.InternalStoragePathHandler</c> (disk-only) with a lookup
	/// against the in-memory <see cref="EpubArchive"/> -- see <see cref="TryGetResourceBytes"/>.
	/// </summary>
	sealed class InMemoryPathHandler(EpubArchive publicationSource) : Java.Lang.Object, WebViewAssetLoader.IPathHandler
	{
		// "new" acknowledges this intentionally shares a name with Java.Lang.Object.Handle (the
		// JNI handle property) -- unrelated members, just a naming collision from the Java
		// interface being called "handle".
		[System.Diagnostics.CodeAnalysis.SuppressMessage("Critical Code Smell", "S927:Parameter names should match base declaration", Justification = "The interface's 'p0' is a name the Java binding generator made up; 'path' says what it is.")]
		public new WebResourceResponse? Handle(string? path)
		{
			if (path is null || !TryGetResourceBytes(publicationSource, path, out byte[] data))
			{
				return new WebResourceResponse(null, null, 404, "Not Found", null, null);
			}

			string mimeType = MimeTypesByExtension.TryGetValue(Path.GetExtension(path), out string? type)
				? type
				: "application/octet-stream";
			return new WebResourceResponse(mimeType, null, new MemoryStream(data));
		}
	}

	/// <summary>
	/// Receives what EpubText.js posts to <c>window.displayBookBridge</c>. The WebView calls it on
	/// the UI thread, once for each message and in the order they were posted. It reads the
	/// handler from the WebView it's given rather than keeping one, so the listener holds no
	/// reference back to the WebView.
	/// </summary>
	sealed class BridgeMessageListener : Java.Lang.Object, WebViewCompat.IWebMessageListener
	{
		[System.Diagnostics.CodeAnalysis.SuppressMessage("Critical Code Smell", "S927:Parameter names should match base declaration", Justification = "The interface's 'p0'...'p4' are names the Java binding generator made up; these say what they are.")]
		public void OnPostMessage(
			Android.Webkit.WebView view,
			WebMessageCompat message,
			Android.Net.Uri sourceOrigin,
			bool isMainFrame,
			JavaScriptReplyProxy replyProxy)
		{
			// EpubReaderView's handler reports its own failures, so there's nothing to observe here.
			if (view is DisplayBook.Viewer.Handlers.ReaderSelectionWebView { BridgeMessageHandler: { } messageHandler } &&
				message.Data is { } data)
			{
				_ = messageHandler(data);
			}
		}
	}

	sealed class ReaderAssetWebViewClient(
		AndroidX.WebKit.WebViewAssetLoader assetLoader,
		Func<string, Task>? navigationHandler) : Android.Webkit.WebViewClient
	{
		readonly Lock navigationQueueLock = new();
		Task navigationQueue = Task.CompletedTask;

		// The only overload Android calls from API 24 on (the app's minimum is 26). The string
		// overload is obsolete in the .NET 11 Android bindings and is left to the base class.
		public override bool ShouldOverrideUrlLoading(Android.Webkit.WebView? view, Android.Webkit.IWebResourceRequest? request)
		{
			return HandleNavigation(request?.Url?.ToString());
		}

		public override Android.Webkit.WebResourceResponse? ShouldInterceptRequest(
			Android.Webkit.WebView? view,
			Android.Webkit.IWebResourceRequest? request)
		{
			return request?.Url is null ? null : assetLoader.ShouldInterceptRequest(request.Url);
		}

		bool HandleNavigation(string? url)
		{
			if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
				!string.Equals(uri.Scheme, "displaybook", StringComparison.OrdinalIgnoreCase) ||
				!string.Equals(uri.Host, "bridge", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			if (navigationHandler is not null)
			{
				QueueNavigation(uri.ToString());
			}

			return true;
		}

		void QueueNavigation(string url)
		{
			lock (navigationQueueLock)
			{
				navigationQueue = ProcessNavigationAsync(navigationQueue, url);
			}
		}

		async Task ProcessNavigationAsync(Task previousNavigation, string url)
		{
			try
			{
				await previousNavigation;
			}
			catch (Exception exception)
			{
				Android.Util.Log.Error(nameof(ReaderAssetWebViewClient), $"Reader bridge navigation queue failed: {exception}");
			}

			try
			{
				if (navigationHandler is not null)
				{
					await navigationHandler(url);
				}
			}
			catch (Exception exception)
			{
				Android.Util.Log.Error(nameof(ReaderAssetWebViewClient), $"Reader bridge navigation failed: {exception}");
			}
		}
	}
}
