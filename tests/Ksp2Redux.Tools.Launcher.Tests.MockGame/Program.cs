
// Mock application used in Ksp2Redux.Tools.Launcher.Tests to act as the game
// Doesn't contain a VersionID; this one is mocked in the test directly

Console.WriteLine("Mock application for KSP2 Redux");
if (args is ["wait-for-stop"])
    Thread.Sleep(TimeSpan.FromSeconds(30));
