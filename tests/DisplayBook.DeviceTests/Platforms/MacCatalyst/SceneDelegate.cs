using DisplayBook.DeviceTests.Runners.HeadlessRunner;
using Foundation;

namespace DisplayBook.DeviceTests;

// Named by UISceneDelegateClassName in Info.plist (the UIKit scene life cycle, https://aka.ms/uiscene). The runner's
// scene delegate serves both runners: the visual runner's MAUI window and the headless runner's window.
[Register("SceneDelegate")]
public class SceneDelegate : MauiTestSceneDelegate
{
}
