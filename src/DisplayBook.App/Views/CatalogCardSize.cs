using CommunityToolkit.Mvvm.ComponentModel;

namespace DisplayBook.App.Views;

/// <summary>
/// The width the catalog's cards are given, shared by its card templates through a page resource. -1 (MAUI's
/// "not set") leaves cards to the CollectionView's columns, as on Android and iOS; Windows sets it to one column's
/// width (see <c>OpdsCatalogPage.windows.cs</c>).
/// </summary>
public sealed partial class CatalogCardSize : ObservableObject
{
	[ObservableProperty]
	public partial double Width { get; set; } = -1;
}
