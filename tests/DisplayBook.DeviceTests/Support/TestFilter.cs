namespace DisplayBook.DeviceTests.Support;

/// <summary>
/// Turns the run's TestFilter (<c>Category=X[,Y]</c> or <c>SkipCategories=X[,Y]</c>) into the headless runner's
/// <c>SkipCategories</c>, as dotnet/maui's and CommunityToolkit.Maui's device tests do: the runner itself only knows
/// categories to skip. XHarness passes the filter as an instrumentation argument on Android and as an environment
/// variable on iOS and Mac Catalyst (tools/device-tests). Windows runs one category per process instead, so it has no
/// filter here. The visual runner ignores the list.
/// </summary>
static partial class TestFilter
{
	public static List<string> GetSkipCategories()
	{
		string? filter = Read();
		if (string.IsNullOrWhiteSpace(filter))
		{
			return [];
		}

		Console.WriteLine($"TestFilter: {filter}");
		const string only = "Category=", skip = "SkipCategories=";
		if (filter.StartsWith(only, StringComparison.Ordinal))
		{
			HashSet<string> run = [.. Split(filter[only.Length..])];
			return [.. AllCategories().Where(category => !run.Contains(category)).Select(category => $"Category={category}")];
		}
		if (filter.StartsWith(skip, StringComparison.Ordinal))
		{
			return [.. Split(filter[skip.Length..]).Select(category => $"Category={category}")];
		}

		throw new ArgumentException($"Unsupported TestFilter '{filter}': use Category=<name> or SkipCategories=<name>.");
	}

	/// <summary>The run's TestFilter, or null when it has none.</summary>
	private static partial string? Read();

	static string[] Split(string categories) =>
		categories.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	static IEnumerable<string> AllCategories() =>
		typeof(TestCategory).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
			.Where(field => field.IsLiteral)
			.Select(field => (string)field.GetRawConstantValue()!);
}
