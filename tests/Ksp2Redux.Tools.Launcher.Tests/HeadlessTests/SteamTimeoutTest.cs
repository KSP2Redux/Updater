using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Ksp2Redux.Tools.Launcher.ViewModels.Steam;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

// SteamKit fails a request that gets no answer in time by cancelling its task, which is not the player cancelling.
public class SteamTimeoutTest
{
    [AvaloniaTest]
    public async Task Download_ReloadsTheActiveProfileBeforeReportingSuccess()
    {
        var fs = new MockFileSystem();
        string root = fs.Path.GetTempPath();
        fs.Directory.CreateDirectory(root);
        var entry = new Ksp2InstallEntry { ExePath = fs.Path.Combine(root, Ksp2Install.KSP2_EXE_NAME) };
        var installs = new Mock<IKsp2InstallService>();
        installs.SetupGet(service => service.Entries).Returns([entry]);
        installs.SetupGet(service => service.ActiveEntry).Returns(entry);
        bool loaded = false;
        bool refreshed = false;
        installs.Setup(service => service.TryLoadKsp2Install()).Callback(() => loaded = fs.File.Exists(entry.ExePath));
        installs.Setup(service => service.NotifyInstallChanged(entry.Id)).Callback(() => refreshed = loaded);
        var downloader = new Mock<ISteamDepotDownloader>();
        downloader.Setup(service => service.DownloadAsync(It.IsAny<uint>(), root, It.IsAny<IProgress<SteamDownloadProgress>>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => fs.File.WriteAllText(entry.ExePath, "original")).Returns(Task.CompletedTask);
        var download = new SteamDownloadViewModel(root, downloader.Object, installs.Object, fs,
            Mock.Of<ILogService>(), LocalizationService.Default);
        bool ready = false;
        download.Completed += (_, path) => ready = path == entry.ExePath && refreshed;
        await download.StartAsync();
        Assert.That(ready, Is.True);
    }

    [AvaloniaTest]
    public async Task PasswordSignIn_SteamTimesOut_ShowsAnErrorInsteadOfWorkingForever()
    {
        var session = new Mock<ISteamSessionService>();
        session.Setup(s => s.SignInWithQrAsync(It.IsAny<Action<string>>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource().Task);
        session.Setup(s => s.SignInWithCredentialsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ISteamGuardPrompt>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException());
        var signIn = new SteamSignInViewModel(session.Object, Mock.Of<ILogService>(), LocalizationService.Default)
        {
            AccountName = "jeb",
            Password = "hunter2"
        };

        await signIn.SignInWithPassword();
        Dispatcher.UIThread.RunJobs();

        Assert.That(signIn.Stage, Is.EqualTo(SteamSignInStage.Choose));
        Assert.That(signIn.ErrorMessage, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task Download_SteamTimesOut_StaysOpenWithAnError()
    {
        var downloader = new Mock<ISteamDepotDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<uint>(), It.IsAny<string>(), It.IsAny<IProgress<SteamDownloadProgress>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException());
        var download = new SteamDownloadViewModel(@"C:\Games\KSP2", downloader.Object, Mock.Of<IKsp2InstallService>(),
            new MockFileSystem(), Mock.Of<ILogService>(), LocalizationService.Default);
        var closed = false;
        download.Completed += (_, _) => closed = true;

        await download.StartAsync();

        Assert.That(closed, Is.False);
        Assert.That(download.ErrorMessage, Is.Not.Null);
        Assert.That(download.IsRunning, Is.False);
    }
}
