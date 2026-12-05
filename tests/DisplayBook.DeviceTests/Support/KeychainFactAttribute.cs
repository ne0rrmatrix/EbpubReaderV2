namespace DisplayBook.DeviceTests.Support;

/// <summary>
/// A fact that needs SecureStorage to keep what it stores, which an unsigned Mac Catalyst test app
/// can't do: the keychain refuses it (error -34018) without a keychain access group. There the test
/// is skipped, unless the build is signed with Signing.local.props (see docs/testing.md), which
/// defines MACCATALYST_KEYCHAIN.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class KeychainFactAttribute : FactAttribute
{
	public KeychainFactAttribute()
	{
#if !MACCATALYST_KEYCHAIN
		if (OperatingSystem.IsMacCatalyst())
		{
			Skip = "The unsigned Mac Catalyst test app can't use the keychain; sign it with Signing.local.props to run this.";
		}
#endif
	}
}
