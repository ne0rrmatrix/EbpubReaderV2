using System.Reflection;

namespace DisplayBook.DeviceTests.Tests;

/// <summary>Checks the test app's own conventions, which the runner relies on.</summary>
[Category(TestCategory.Infrastructure)]
public class InfrastructureTests
{
	/// <summary>
	/// On Windows the tests run one category per process, so a test class without a category
	/// would never run there, and one with two would run twice.
	/// </summary>
	[Fact]
	public void EveryTestClassHasOneCategory()
	{
		string[] wrong = [.. typeof(InfrastructureTests).Assembly.GetTypes()
			.Where(type => !type.IsAbstract && type.GetMethods().Any(method => method.GetCustomAttributes<FactAttribute>(inherit: true).Any()))
			.Where(type => type.GetCustomAttributes<CategoryAttribute>(inherit: true).Count() != 1)
			.Select(type => type.FullName!)];

		Assert.Empty(wrong);
	}

	/// <summary>Every category a class names is one of <see cref="TestCategory"/>'s constants.</summary>
	[Fact]
	public void EveryCategoryIsATestCategoryConstant()
	{
		HashSet<string> known = [.. typeof(TestCategory).GetFields(BindingFlags.Public | BindingFlags.Static)
			.Where(field => field.IsLiteral)
			.Select(field => (string)field.GetRawConstantValue()!)];

		string[] unknown = [.. typeof(InfrastructureTests).Assembly.GetTypes()
			.SelectMany(type => type.GetCustomAttributes<CategoryAttribute>(inherit: false))
			.Select(attribute => attribute.Category)
			.Where(category => !known.Contains(category))
			.Distinct()];

		Assert.Empty(unknown);
	}

	/// <summary>
	/// Alerts from the shell's pages reach <see cref="TestDialogs"/>, not the platform. MAUI looks its
	/// keyed dialog services up only when the window's services are an <c>IKeyedServiceProvider</c>;
	/// without that, the page tests' confirmations show as real dialogs and wait for someone to tap them.
	/// </summary>
	[UIFact]
	public async Task ShellAlertsGoToTestDialogs()
	{
		Shell shell = await TestApp.GetShellAsync();
		TestDialogs.Reset();
		TestDialogs.AnswerNextAlert(true);

		bool accepted = await Wait.ForAsync(
			shell.DisplayAlertAsync("Infrastructure check", "Answered by TestDialogs?", "Yes", "No"),
			"TestDialogs to answer the alert");

		Assert.True(accepted);
		Assert.Equal("Answered by TestDialogs?", Assert.Single(TestDialogs.Alerts).Message);
		TestDialogs.Reset();
	}
}
