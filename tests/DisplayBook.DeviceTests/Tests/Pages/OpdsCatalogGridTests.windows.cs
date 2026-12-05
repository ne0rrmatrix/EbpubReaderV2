using System.Net;
using System.Net.Sockets;
using DisplayBook.App.Views;
using DisplayBook.DeviceTests.Support;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinImage = Microsoft.UI.Xaml.Controls.Image;
using WinItemContainer = Microsoft.UI.Xaml.Controls.ItemContainer;
using WinPoint = Windows.Foundation.Point;

namespace DisplayBook.DeviceTests.Tests.Pages;

/// <summary>
/// The catalog's cards as WinUI lays them out. Windows' CollectionView draws a grid with a UniformGridLayout, which
/// gives every cell the width the first card asks for and fits as many as it can, up to the span. A cover drawn to
/// fill its box asks for all the width it's offered, so with covers loaded the grid became a one-column list.
/// </summary>
[Category(TestCategory.OpdsCatalogPage)]
public sealed class OpdsCatalogGridTests : OpdsPageTest, IDisposable
{
	const string coveredFeed = "http://calibre.test:8080/opds/covered";

	// A 1×1 PNG: the cover's own size doesn't matter, only that one loads.
	static readonly byte[] coverPng = Convert.FromBase64String(
		"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

	// Covers are loaded by MAUI's image loader, not the app's HttpClient, so the fake network can't serve them: this
	// serves the one cover over real HTTP on this machine, as a Calibre server would.
	readonly HttpListener coverServer = new();

	[UIFact]
	public async Task Folders_AreLaidOutInColumns()
	{
		await OpenSectionAsync(await OpenCatalogAsync(), "By Authors");
		OpdsCatalogPage page = await TestApp.WaitForPageAsync<OpdsCatalogPage>();

		await AssertFirstRowIsFullAsync(page);
	}

	[UIFact]
	public async Task BooksWithCovers_AreLaidOutInColumns()
	{
		string coverUrl = ServeCover();
		FakeNetwork.Opds.OnUrl(coveredFeed, $"""
			<feed xmlns="http://www.w3.org/2005/Atom">
			  <id>calibre:covered</id>
			  <title>Covered books</title>
			  {string.Concat(Enumerable.Range(1, 12).Select(id => $"""
			    <entry>
			      <id>calibre:covered:{id}</id>
			      <title>Covered book {id}</title>
			      <author><name>Some Author</name></author>
			      <link rel="http://opds-spec.org/thumbnail" type="image/png" href="{coverUrl}?book={id}"/>
			      <link rel="http://opds-spec.org/acquisition" type="application/epub+zip" href="/get/epub/{id}/Calibre_Library"/>
			    </entry>
			    """))}
			</feed>
			""");
		await OpenCatalogAsync(coveredFeed);
		OpdsCatalogPage page = await TestApp.WaitForPageAsync<OpdsCatalogPage>();
		CollectionView entries = page.FindByName<CollectionView>("EntriesCollection");

		await Wait.UntilAsync(() => LoadedCovers(entries) >= 3, "the covers to load");

		await AssertFirstRowIsFullAsync(page);

		// And in a narrower window, a few columns fewer, where a card a pixel or two too wide for its share loses one.
		Microsoft.Maui.Controls.Window window = page.Window!;
		double width = window.Width;
		GridItemsLayout grid = (GridItemsLayout)entries.ItemsLayout;
		int wideSpan = grid.Span;
		try
		{
			// 700 (span 4) from a wide window; from one already about that wide (CI's), 200 narrower.
			window.Width = Math.Min(700, width - 200);
			await Wait.UntilAsync(() => grid.Span < wideSpan, "the narrower window to take fewer columns");
			await AssertFirstRowIsFullAsync(page);
		}
		finally
		{
			window.Width = width;
		}
	}

	public void Dispose()
	{
		if (coverServer.IsListening)
		{
			coverServer.Stop();
		}

		coverServer.Close();
	}

	string ServeCover()
	{
		using TcpListener probe = new(IPAddress.Loopback, 0);
		probe.Start();
		int port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();

		string prefix = $"http://localhost:{port}/";
		coverServer.Prefixes.Add(prefix);
		coverServer.Start();
		_ = Task.Run(async () =>
		{
			while (coverServer.IsListening)
			{
				HttpListenerContext context;
				try
				{
					context = await coverServer.GetContextAsync();
				}
				catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
				{
					return;
				}

				context.Response.ContentType = "image/png";
				await context.Response.OutputStream.WriteAsync(coverPng);
				context.Response.Close();
			}
		});
		return $"{prefix}cover.png";
	}

	// The cards that share the first card's row: as many as the page's span allows, or all of them when there are
	// fewer.
	static async Task AssertFirstRowIsFullAsync(OpdsCatalogPage page)
	{
		CollectionView entries = page.FindByName<CollectionView>("EntriesCollection");
		int span = ((GridItemsLayout)entries.ItemsLayout).Span;
		int expected = Math.Min(span, page.ViewModel.Entries.Count);
		Assert.True(expected >= 2, $"The window is too narrow for a grid: span {span}, {page.ViewModel.Entries.Count} entries.");

		// Give the layout a moment to settle after the last cover loaded, then it has to hold.
		await Task.Delay(500);
		int inFirstRow = 0;
		await Wait.UntilAsync(() =>
		{
			inFirstRow = CardsInFirstRow(entries);
			return inFirstRow >= expected;
		}, () => $"{expected} cards side by side (span {span}); the first row has {inFirstRow}. {DescribeLayout(page, entries)}", TimeSpan.FromSeconds(10));

		Assert.Equal(expected, inFirstRow);
	}

	static int CardsInFirstRow(CollectionView entries)
	{
		if (entries.Handler?.PlatformView is not UIElement itemsView)
		{
			return 0;
		}

		// Containers the repeater has recycled are parked far off screen; only the ones on it count.
		List<WinPoint> origins = [.. Descendants(itemsView)
			.OfType<WinItemContainer>()
			.Where(container => container.ActualWidth > 0)
			.Select(container => container.TransformToVisual(itemsView).TransformPoint(new WinPoint(0, 0)))
			.Where(origin => origin.X >= 0 && origin.Y >= 0)];
		if (origins.Count == 0)
		{
			return 0;
		}

		double top = origins.Min(origin => origin.Y);
		return origins.Count(origin => Math.Abs(origin.Y - top) < 1);
	}

	// The widths involved, for a failure: where the space went when fewer cards fit than the span asks for.
	static string DescribeLayout(OpdsCatalogPage page, CollectionView entries)
	{
		if (entries.Handler?.PlatformView is not FrameworkElement itemsView)
		{
			return "no platform view";
		}

		double cardWidth = ((CatalogCardSize)page.Resources["CardSize"]).Width;
		FrameworkElement? repeater = Descendants(itemsView).OfType<Microsoft.UI.Xaml.Controls.ItemsRepeater>().FirstOrDefault();
		string layout = (itemsView as Microsoft.UI.Xaml.Controls.ItemsView)?.Layout is Microsoft.UI.Xaml.Controls.UniformGridLayout grid
			? $"layout min item {grid.MinItemWidth}, column spacing {grid.MinColumnSpacing}, stretch {grid.ItemsStretch}, max {grid.MaximumRowsOrColumns}"
			: "no uniform grid";
		IEnumerable<string> cells = Descendants(itemsView)
			.OfType<WinItemContainer>()
			.Where(container => container.ActualWidth > 0)
			.Select(container => (Container: container, Origin: container.TransformToVisual(itemsView).TransformPoint(new WinPoint(0, 0))))
			.Where(cell => cell.Origin.X >= 0 && cell.Origin.Y >= 0)
			.Take(6)
			.Select(cell => $"({cell.Origin.X:0.#},{cell.Origin.Y:0.#}) {cell.Container.ActualWidth:0.#} wide, wants {cell.Container.DesiredSize.Width:0.#}, margin {cell.Container.Margin.Left}/{cell.Container.Margin.Right}, padding {cell.Container.Padding.Left}/{cell.Container.Padding.Right}");
		return $"Page {page.Width:0.#}, list {entries.Width:0.#} (platform {itemsView.ActualWidth:0.#}), repeater {repeater?.ActualWidth:0.#}, card width {cardWidth:0.#}, scale {itemsView.XamlRoot?.RasterizationScale}; {layout}; cells: {string.Join("; ", cells)}";
	}

	static int LoadedCovers(CollectionView entries) =>
		entries.Handler?.PlatformView is UIElement itemsView
			? Descendants(itemsView).OfType<WinImage>().Count(image => image.Source is BitmapImage { PixelWidth: > 0 })
			: 0;

	static IEnumerable<DependencyObject> Descendants(DependencyObject root)
	{
		int count = VisualTreeHelper.GetChildrenCount(root);
		for (int index = 0; index < count; index++)
		{
			DependencyObject child = VisualTreeHelper.GetChild(root, index);
			yield return child;
			foreach (DependencyObject descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}
}
