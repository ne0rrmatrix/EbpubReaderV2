using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinItemsRepeater = Microsoft.UI.Xaml.Controls.ItemsRepeater;

namespace DisplayBook.App.Views;

public partial class OpdsCatalogPage
{
	// Windows' CollectionView lays a grid out with WinUI's UniformGridLayout, which gives every cell the width the
	// first card asks for and fits as many cells across as it can, up to the span. A card can ask for all the width
	// it's offered (a book card did, once its cover loaded, while covers were drawn to fill their box), which made a
	// one-column list of the grid. Giving each card exactly a column's width keeps the span's columns.
	//
	// The width shared out is the cards' own: the ItemsRepeater that lays them out, inside the list's scroll bar. Where
	// Windows always shows scroll bars (an accessibility setting, and CI's runners), the bar takes its width from the
	// list's, so sharing out the list's width lost a column. The pixel taken off each card absorbs rounding.
	CatalogCardSize CardSize => (CatalogCardSize)Resources["CardSize"];

	WinItemsRepeater? cardsPanel;

	partial void SizeCardsToColumns()
	{
		FindCardsPanel();
		double width = cardsPanel is { ActualWidth: > 0 } ? cardsPanel.ActualWidth : EntriesCollection.Width;
		if (width <= 0 || EntriesCollection.ItemsLayout is not GridItemsLayout grid || grid.Span < 1)
		{
			return;
		}

		double cardWidth = Math.Floor((width - (grid.HorizontalItemSpacing * (grid.Span - 1))) / grid.Span) - 1;
		if (cardWidth > 0)
		{
			CardSize.Width = cardWidth;
		}
	}

	// The repeater exists once the list's template is applied. It's resized when a scroll bar appears or goes, which
	// the list itself isn't, so the cards are sized again then.
	void FindCardsPanel()
	{
		if (cardsPanel is not null || EntriesCollection.Handler?.PlatformView is not FrameworkElement list)
		{
			return;
		}

		cardsPanel = FindDescendant<WinItemsRepeater>(list);
		if (cardsPanel is null)
		{
			list.Loaded -= OnEntriesListLoaded;
			list.Loaded += OnEntriesListLoaded;
			return;
		}

		cardsPanel.SizeChanged += (_, _) => SizeCardsToColumns();
	}

	void OnEntriesListLoaded(object sender, RoutedEventArgs e)
	{
		((FrameworkElement)sender).Loaded -= OnEntriesListLoaded;
		SizeCardsToColumns();
	}

	static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
	{
		int count = VisualTreeHelper.GetChildrenCount(root);
		for (int index = 0; index < count; index++)
		{
			DependencyObject child = VisualTreeHelper.GetChild(root, index);
			if (child is T match)
			{
				return match;
			}

			if (FindDescendant<T>(child) is T descendant)
			{
				return descendant;
			}
		}

		return null;
	}
}
