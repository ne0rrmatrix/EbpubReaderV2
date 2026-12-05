using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;
using DisplayBook.App.Services;
using DisplayBook.DeviceTests.Support;

namespace DisplayBook.DeviceTests.Tests;

/// <summary>
/// BookImportService's threading and cancellation, called the way LibraryViewModel calls it: from the UI
/// thread. Only the picker (here FakeBookPicker) needs that thread; the import itself must run off it.
/// </summary>
[Category(TestCategory.BookImport)]
public class BookImportServiceTests : AppDataTest
{
	static IBookImportService ImportService => TestApp.GetService<IBookImportService>();

	[UIFact]
	public async Task ImportFolder_RunsOffTheUIThread()
	{
		string folder = Directory.CreateTempSubdirectory("displaybook-import-").FullName;
		for (int index = 0; index < 3; index++)
		{
			File.Copy(TestEpub.Write($"Folder Book {index}"), Path.Combine(folder, $"book{index}.epub"));
		}

		File.WriteAllText(Path.Combine(folder, "notes.txt"), "Not a book.");
		FakeBookPicker.NextFolder = folder;
		ProgressRecorder progress = new();

		IReadOnlyList<BookSummary> imported = await ImportService.ImportFolderAsync(progress, CancellationToken.None);

		Assert.True(MainThread.IsMainThread);
		Assert.Equal(["Folder Book 0", "Folder Book 1", "Folder Book 2"], imported.Select(book => book.Title).Order());
		Assert.NotEmpty(progress.Reports);
		Assert.All(progress.Reports, report => Assert.False(report.OnMainThread, $"\"{report.Progress.Stage}: {report.Progress.CurrentItem}\" was reported from the UI thread."));
	}

	[UIFact]
	public async Task ImportFile_RunsOffTheUIThread()
	{
		FakeBookPicker.NextFile = TestEpub.Write("Single Book");
		ProgressRecorder progress = new();

		IReadOnlyList<BookSummary> imported = await ImportService.ImportFileAsync(progress, CancellationToken.None);

		Assert.True(MainThread.IsMainThread);
		Assert.Equal("Single Book", Assert.Single(imported).Title);
		Assert.NotEmpty(progress.Reports);
		Assert.All(progress.Reports, report => Assert.False(report.OnMainThread, $"\"{report.Progress.Stage}: {report.Progress.CurrentItem}\" was reported from the UI thread."));
	}

	[UIFact]
	public async Task CancellingAFolderImport_StopsPromptlyAndLeavesNothingBehind()
	{
		const int bookCount = 12;
		string folder = Directory.CreateTempSubdirectory("displaybook-large-").FullName;
		for (int index = 0; index < bookCount; index++)
		{
			WriteLargeEpub($"Large Book {index:00}", Path.Combine(folder, $"book{index:00}.epub"), megabytes: 4);
		}

		FakeBookPicker.NextFolder = folder;
		ProgressRecorder progress = new();
		using CancellationTokenSource cancellation = new();
		Task<IReadOnlyList<BookSummary>> import = ImportService.ImportFolderAsync(progress, cancellation.Token);

		await Wait.UntilAsync(() => progress.BooksDone >= 1 || import.IsCompleted, "the first book of the folder import");
		Assert.False(import.IsCompleted, "The import finished before it could be cancelled.");
		Stopwatch sinceCancel = Stopwatch.StartNew();
		await cancellation.CancelAsync();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => import);
		sinceCancel.Stop();

		// Generous for a slow emulator: the import stops at its next buffered read, not at the end of the book.
		Assert.InRange(sinceCancel.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
		Assert.True(MainThread.IsMainThread);

		// Every book that made it into the catalog is whole, and nothing else was left on disk.
		IReadOnlyList<BookSummary> books = await TestApp.GetService<IBookCatalogService>().GetBooksAsync();
		Assert.InRange(books.Count, 1, bookCount - 1);
		Assert.All(books, book => Assert.True(File.Exists(BookStorageService.GetBookFilePath(book.Id)), $"{book.Title} has no .epub file."));
		Assert.Equal(
			books.Select(book => book.Id).Order(StringComparer.Ordinal),
			Directory.EnumerateFiles(BookStorageService.BooksRoot).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal));
		string importsRoot = Path.Combine(FileSystem.CacheDirectory, "DisplayBookImports");
		Assert.False(Directory.Exists(importsRoot) && Directory.EnumerateFileSystemEntries(importsRoot).Any(), "The import's staging files were left behind.");
	}

	[UIFact]
	public async Task ImportFolder_CancelledBeforeItStarts_DeletesThePickedFolderCopy()
	{
		// The Android and Apple pickers copy the picked folder into the cache, and the import deletes that copy when it ends.
		string pickedCopy = Path.Combine(FileSystem.CacheDirectory, "DisplayBookFolderSelections", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(pickedCopy);
		File.Copy(TestEpub.Write("Never Imported"), Path.Combine(pickedCopy, "book.epub"));
		FakeBookPicker.NextFolder = pickedCopy;

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImportService.ImportFolderAsync(null, new CancellationToken(canceled: true)));

		Assert.False(Directory.Exists(pickedCopy));
		Assert.Empty(await TestApp.GetService<IBookCatalogService>().GetBooksAsync());
	}

	/// <summary>A test EPUB with an incompressible <paramref name="megabytes"/> MB entry, so copying and hashing it take a while.</summary>
	static void WriteLargeEpub(string title, string path, int megabytes)
	{
		File.Copy(TestEpub.Write(title), path);
		byte[] chunk = new byte[1024 * 1024];
		using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Update);
		using Stream padding = zip.CreateEntry("OEBPS/Misc/padding.bin", CompressionLevel.NoCompression).Open();
		for (int index = 0; index < megabytes; index++)
		{
			Random.Shared.NextBytes(chunk);
			padding.Write(chunk);
		}
	}

	/// <summary>Records each progress report and whether it came from the UI thread. Reports arrive on whatever thread the import is on.</summary>
	sealed class ProgressRecorder : IProgress<BookImportProgress>
	{
		readonly ConcurrentQueue<(BookImportProgress Progress, bool OnMainThread)> reports = new();
		int booksDone;

		public IReadOnlyCollection<(BookImportProgress Progress, bool OnMainThread)> Reports => reports;

		public int BooksDone => Volatile.Read(ref booksDone);

		public void Report(BookImportProgress value)
		{
			reports.Enqueue((value, MainThread.IsMainThread));
			if (value.Stage == "Importing books" && value.Completed > BooksDone)
			{
				Volatile.Write(ref booksDone, value.Completed);
			}
		}
	}
}
