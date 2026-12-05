namespace DisplayBook.App.Views;

public partial class OpdsCatalogPage
{
	// Windows' CollectionView lays a grid out with WinUI's UniformGridLayout, which gives every cell the width the
	// first card asks for and fits as many cells across as it can, up to the span. A book card asks for all the width
	// it's offered once its cover loads (the cover is drawn to fill its box), so a feed of books came out as a
	// one-column list. Giving each card exactly a column's width keeps the span's columns. The pixel taken off each
	// absorbs rounding, so the last column still fits.
	CatalogCardSize CardSize => (CatalogCardSize)Resources["CardSize"];

	partial void SizeCardsToColumns()
	{
		double width = EntriesCollection.Width;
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
}
