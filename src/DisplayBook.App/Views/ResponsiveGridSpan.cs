namespace DisplayBook.App.Views;

/// <summary>
/// Computes how many columns a cover grid should show, based on available width and a fixed
/// target column width. Columns are always sized close to <see cref="TargetItemWidth"/>, so the cards keep much
/// the same shape instead of being stretched into whatever a fixed column count produces.
/// </summary>
static class ResponsiveGridSpan
{
	/// <summary>Target width, in device-independent units, for a single grid column.</summary>
	public const double TargetItemWidth = 150;

	const double itemSpacing = 10;
	const double assumedPagePadding = 32;

	public static int Compute(double width)
	{
		if (width <= 0)
		{
			return 1;
		}

		DeviceIdiom idiom = DeviceInfo.Idiom;
		int minColumns = idiom == DeviceIdiom.Phone ? 1 : 2;

		double usableWidth = Math.Max(width - assumedPagePadding, TargetItemWidth);
		int columns = (int)((usableWidth + itemSpacing) / (TargetItemWidth + itemSpacing));
		return Math.Max(columns, minColumns);
	}
}