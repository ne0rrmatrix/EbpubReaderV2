using Android.Database;
using Android.Provider;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;

namespace DisplayBook.App.Services;

public sealed partial class BookPickerService : IBookPickerService
{
	public async partial Task<string?> PickFolderAsync(IProgress<BookImportProgress>? progress, CancellationToken cancellationToken)
	{
		if (Platform.CurrentActivity is not MainActivity activity)
		{
			return null;
		}

		string? uriString = await activity.PickFolderUriAsync();
		cancellationToken.ThrowIfCancellationRequested();
		if (string.IsNullOrWhiteSpace(uriString))
		{
			return null;
		}

		string destination = Path.Combine(FileSystem.CacheDirectory, "DisplayBookFolderSelections", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(destination);
		try
		{
			Android.Net.Uri treeUri = Android.Net.Uri.Parse(uriString) ?? throw new IOException("Android returned an invalid folder URI.");
			string documentId = DocumentsContract.GetTreeDocumentId(treeUri) ?? throw new IOException("Android returned an invalid folder document.");
			Android.Content.ContentResolver resolver = activity.ContentResolver ?? throw new IOException("Android returned an invalid content resolver.");
			// The copy runs off the UI thread, so a large folder doesn't freeze the UI and a cancel is acted on at once.
			await Task.Run(() => CopySelectedFolderAsync(resolver, treeUri, documentId, destination, progress, cancellationToken), cancellationToken);
			return destination;
		}
		catch
		{
			if (Directory.Exists(destination))
			{
				Directory.Delete(destination, recursive: true);
			}

			throw;
		}
	}

	/// <summary>
	/// Copies what the import reads from the picked folder into the app's cache: every file when the folder is itself an
	/// unpacked EPUB (it has a META-INF folder), otherwise only the .epub files, from the folder and its subfolders.
	/// </summary>
	static Task CopySelectedFolderAsync(
		Android.Content.ContentResolver resolver,
		Android.Net.Uri treeUri,
		string documentId,
		string destination,
		IProgress<BookImportProgress>? progress,
		CancellationToken cancellationToken)
	{
		List<DocumentEntry> children = ListChildren(resolver, treeUri, documentId);
		bool isUnpackedEpub = children.Exists(child => child.IsDirectory && string.Equals(child.Name, "META-INF", StringComparison.OrdinalIgnoreCase));
		return CopyDocumentTreeAsync(resolver, treeUri, children, destination, isUnpackedEpub, progress, cancellationToken);
	}

	static async Task CopyDocumentTreeAsync(
		Android.Content.ContentResolver resolver,
		Android.Net.Uri treeUri,
		List<DocumentEntry> children,
		string destination,
		bool copyEveryFile,
		IProgress<BookImportProgress>? progress,
		CancellationToken cancellationToken)
	{
		foreach (DocumentEntry child in children)
		{
			cancellationToken.ThrowIfCancellationRequested();
			string destinationPath = EpubPackageReader.ResolveWithinRoot(destination, child.Name);
			if (child.IsDirectory)
			{
				await CopyDocumentTreeAsync(resolver, treeUri, ListChildren(resolver, treeUri, child.Id), destinationPath, copyEveryFile, progress, cancellationToken);
				continue;
			}

			if (!copyEveryFile && !string.Equals(Path.GetExtension(child.Name), ".epub", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			Android.Net.Uri childUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, child.Id)
				?? throw new IOException("Android could not open an item in the selected folder.");
			await using Stream? input = resolver.OpenInputStream(childUri);
			if (input is null)
			{
				continue;
			}

			Directory.CreateDirectory(destination);
			await using FileStream output = File.Create(destinationPath);
			await input.CopyToAsync(output, cancellationToken);
			progress?.Report(new BookImportProgress("Copying selected folder", child.Name, 0, 0));
		}
	}

	static List<DocumentEntry> ListChildren(Android.Content.ContentResolver resolver, Android.Net.Uri treeUri, string documentId)
	{
		Android.Net.Uri childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, documentId)
			?? throw new IOException("Android could not enumerate the selected folder.");
		string[] projection = ["document_id", "_display_name", "mime_type"];
		using ICursor cursor = resolver.Query(childrenUri, projection, null, null, null) ?? throw new IOException("Android could not read the selected folder.");
		List<DocumentEntry> children = [];
		while (cursor.MoveToNext())
		{
			string? childId = cursor.GetString(cursor.GetColumnIndexOrThrow("document_id"));
			string? displayName = cursor.GetString(cursor.GetColumnIndexOrThrow("_display_name"));
			string? mimeType = cursor.GetString(cursor.GetColumnIndexOrThrow("mime_type"));
			string safeName = Path.GetFileName(displayName ?? string.Empty);
			if (string.IsNullOrWhiteSpace(childId) || string.IsNullOrWhiteSpace(safeName) || string.IsNullOrWhiteSpace(mimeType))
			{
				continue;
			}

			children.Add(new DocumentEntry(childId, safeName, string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.OrdinalIgnoreCase)));
		}

		return children;
	}

	sealed record DocumentEntry(string Id, string Name, bool IsDirectory);
}
