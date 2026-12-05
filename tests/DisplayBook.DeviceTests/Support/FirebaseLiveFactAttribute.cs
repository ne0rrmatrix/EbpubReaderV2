using DisplayBook.App.Services.Sync;

namespace DisplayBook.DeviceTests.Support;

/// <summary>
/// A fact that talks to the real Firebase project, so it needs the Web API key (see
/// <see cref="FirebaseOptions"/>). Without one, as on CI, the test is skipped. With
/// <c>needsKeychain</c>, it is also skipped where a <see cref="KeychainFactAttribute"/> is.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FirebaseLiveFactAttribute : FactAttribute
{
	public FirebaseLiveFactAttribute(bool needsKeychain = false)
	{
		if (string.IsNullOrEmpty(FirebaseOptions.WebApiKey))
		{
			Skip = "No Firebase Web API key in this build: set MY_APP_SECRET (Windows) or FirebaseWebApiKeyEncoded in src/DisplayBook.App/Secrets.local.props.";
			return;
		}

		if (needsKeychain)
		{
			Skip = new KeychainFactAttribute().Skip;
		}
	}
}
