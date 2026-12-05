namespace DisplayBook.Viewer.Models;

/// <summary>A position the reader reports, and what moved it there.</summary>
public sealed class ReaderLocationChangedEventArgs(EpubLocator locator, bool isSetByApp) : EventArgs
{
	public EpubLocator Locator { get; } = locator;

	/// <summary>
	/// True when the reader arrived here because the app sent it (<see cref="Controls.EpubReaderView.SetLocatorAsync"/>:
	/// a book's start position, or one synced from another device) and the user hasn't touched the reader since. Such a
	/// position isn't a new place the user read to, so it shouldn't be synced back out as one.
	/// </summary>
	public bool IsSetByApp { get; } = isSetByApp;
}
