using Xunit.Abstractions;
using Xunit.Sdk;

namespace DisplayBook.DeviceTests.Support;

/// <summary>
/// The test categories: one per test class, given with <see cref="CategoryAttribute"/>. A run can be
/// limited to one (<c>TestFilter=Category=X</c>), and on Windows tools/device-tests/windows.ps1 runs
/// each category in a process of its own. A test without a category is never run that way, which
/// <see cref="Tests.InfrastructureTests"/> guards against.
/// </summary>
public static class TestCategory
{
	public const string AppStartup = nameof(AppStartup);
	public const string BonjourDiscovery = nameof(BonjourDiscovery);
	public const string BookDatabase = nameof(BookDatabase);
	public const string BookDetailsPage = nameof(BookDetailsPage);
	public const string BookImport = nameof(BookImport);
	public const string BookStorage = nameof(BookStorage);
	public const string DownloadCenter = nameof(DownloadCenter);
	public const string DownloadQueue = nameof(DownloadQueue);
	public const string FirebaseAuth = nameof(FirebaseAuth);
	public const string FirebaseLive = nameof(FirebaseLive);
	public const string GoogleBooksOptions = nameof(GoogleBooksOptions);
	public const string Infrastructure = nameof(Infrastructure);
	public const string LibraryPage = nameof(LibraryPage);
	public const string OpdsBookPage = nameof(OpdsBookPage);
	public const string OpdsCatalogCache = nameof(OpdsCatalogCache);
	public const string OpdsCatalogPage = nameof(OpdsCatalogPage);
	public const string OpdsServerRepository = nameof(OpdsServerRepository);
	public const string OpdsServersPage = nameof(OpdsServersPage);
	public const string OpdsSignIn = nameof(OpdsSignIn);
	public const string ReaderPage = nameof(ReaderPage);
	public const string SettingsPage = nameof(SettingsPage);
	public const string ValueConverters = nameof(ValueConverters);
}

/// <summary>Puts every test of a class in a <see cref="TestCategory"/>, as the xUnit trait <c>Category</c>.</summary>
[TraitDiscoverer("DisplayBook.DeviceTests.Support.CategoryDiscoverer", "DisplayBook.DeviceTests")]
[AttributeUsage(AttributeTargets.Class)]
public sealed class CategoryAttribute(string category) : Attribute, ITraitAttribute
{
	public string Category { get; } = category;
}

/// <summary>Reports a <see cref="CategoryAttribute"/> as the trait <c>Category</c>.</summary>
public sealed class CategoryDiscoverer : ITraitDiscoverer
{
	public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
	{
		ArgumentNullException.ThrowIfNull(traitAttribute);
		string category = traitAttribute.GetConstructorArguments().Cast<string>().Single();
		yield return new KeyValuePair<string, string>("Category", category);
	}
}
