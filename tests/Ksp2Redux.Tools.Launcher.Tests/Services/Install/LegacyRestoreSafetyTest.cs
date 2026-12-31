using System.IO.Compression;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

// Exercise the plan and the real ZIP reader together, including the point at which a
// bundle revert would change files outside the archive.
public class LegacyRestoreSafetyTest
{
    private readonly RealFileSystem _fs = new();
    private string _parent = null!;
    private string _root = null!;
    private string _archive = null!;
    private Ksp2InstallEntry _entry = null!;
    private InstallPlanService _service = null!;
    private readonly List<string> _messages = [];
    private int _reads;
    private int _reverts;
    private Action? _onOpen;
    private Action? _onRevert;

    [SetUp]
    public void SetUp()
    {
        _parent = _fs.Path.Combine(_fs.Path.GetTempPath(), $"redux-restore-{Guid.NewGuid():N}");
        _root = _fs.Path.Combine(_parent, "Game");
        _archive = At("uninstall.zip");
        _entry = new Ksp2InstallEntry { ExePath = At(Ksp2Install.KSP2_EXE_NAME) };
        _messages.Clear();
        _reads = _reverts = 0;
        _onOpen = _onRevert = null;
        _fs.Directory.CreateDirectory(At("KSP2_x64_Data/StreamingAssets"));
        Put(Ksp2Install.KSP2_EXE_NAME, "current game");
        Put("KSP2_x64_Data/Managed/Assembly-CSharp.dll", "current code");
        using (var stream = _fs.File.Create(_archive))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var game = zip.CreateEntry(Ksp2Install.KSP2_EXE_NAME, CompressionLevel.NoCompression).Open())
                game.Write("original game"u8);
            using var code = zip.CreateEntry("KSP2_x64_Data/Managed/Assembly-CSharp.dll", CompressionLevel.NoCompression).Open();
            code.Write("original code"u8);
        }

        var realZip = new ZipFileService(_fs);
        var state = new InstallationStateService(_fs, realZip);
        var reader = new Mock<IZipFileService>(MockBehavior.Strict);
        reader.Setup(zip => zip.OpenRead(_archive)).Returns(() =>
        {
            _reads++;
            _onOpen?.Invoke();
            return realZip.OpenRead(_archive);
        });
        reader.Setup(zip => zip.ExtractToDirectory(It.IsAny<IZipArchive>(), _root, true))
            .Callback<IZipArchive, string, bool>(realZip.ExtractToDirectory);
        var cache = new CacheService(_fs, reader.Object, state);
        var config = new LauncherConfig { Ksp2Installs = [_entry], ActiveKsp2InstallId = _entry.Id };
        string storage = _fs.Path.Combine(_parent, "storage");
        _fs.Directory.CreateDirectory(storage);
        var configuration = Mock.Of<ILauncherConfigService>(s => s.Config == config && s.GetLocalStorageDirectory() == storage);
        var environment = new MockEnvironmentProvider { ProcessPath = _fs.Path.Combine(_parent, "launcher.exe") };
        var disk = Mock.Of<IDiskSpaceService>(s => s.GetAvailableFreeSpace(It.IsAny<string>()) == long.MaxValue);
        var downloads = new PatchDownloadService(_fs, Mock.Of<IManifestReleasesFeedProviderService>(), Mock.Of<ILogService>(), disk);
        var bundles = new Mock<IBundleConversionService>();
        bundles.Setup(b => b.RevertAsync(_root, It.IsAny<Action<LogMessage>>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                _reverts++;
                _onRevert?.Invoke();
            });
        _service = new InstallPlanService(_fs, cache, environment, Mock.Of<IAssemblyService>(),
            Mock.Of<IModuleDefinitionService>(), realZip, disk, downloads, configuration, state, bundles.Object);
    }

    [TearDown]
    public void TearDown() => _fs.Directory.Delete(_parent, recursive: true);

    private string At(string path) => _fs.Path.Combine(_root, path.Replace('/', _fs.Path.DirectorySeparatorChar));

    private void Put(string path, string text)
    {
        _fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(At(path))!);
        _fs.File.WriteAllText(At(path), text);
    }

    private Dictionary<string, byte[]> Snapshot() =>
        _fs.Directory.EnumerateFiles(_parent, "*", SearchOption.AllDirectories).ToDictionary(path => path, _fs.File.ReadAllBytes);

    private Task Apply(InstallPlan plan, CancellationToken ct = default) =>
        _service.ApplyToFolder(plan, _root, line => _messages.Add(line.English), (_, _) => { }, (_, _) => { }, ct);

    private void DamageLastEntry()
    {
        var bytes = _fs.File.ReadAllBytes(_archive);
        int offset = bytes.AsSpan().IndexOf("original code"u8);
        Assert.That(offset, Is.GreaterThan(0));
        bytes[offset] ^= 1;
        _fs.File.WriteAllBytes(_archive, bytes);
    }

    private string EmptyPatch()
    {
        string path = _fs.Path.Combine(_parent, "empty.patch");
        using var stream = _fs.File.Create(path);
        using var patch = new ZipArchive(stream, ZipArchiveMode.Create);
        using var manifest = patch.CreateEntry("manifest.json").Open();
        manifest.Write("{\"operations\":[]}"u8);
        return path;
    }

    [TestCase("repatch")]
    [TestCase("revert")]
    [TestCase("uninstall")]
    [TestCase("rollback")]
    public async Task LooseFilesRemainRecoverableOutsideTheGame(string operation)
    {
        string[] loose =
        [
            "player-notes.txt", "Screenshots/Old/Screenshot-1.txt", "KSP2_x64_Data/Managed/LongLived.old.txt",
            "KSP2_x64_Data/Managed/OldPlugin.dll", "Redux/Other/personal.bin", "KSP2_x64_Data/StreamingAssets/ReduxSDK/extra.txt"
        ];
        string[] mods = ["Mods/user.cfg", "BepInEx/plugins/tool.dll", "scripts/live.lua", "GameData/Mods/a.cfg", "KSP2_x64_Data/Mods/b.cfg"];
        string[] settings = ["Redux/Config/old.json", "Redux/config.json", "feature_defaults.cfg", "disabled_plugins.cfg"];
        foreach (var path in loose.Concat(mods).Concat(settings))
            Put(path, path);
        Put("KSP2_x64_Data/StreamingAssets/stock.bundle", "stock");
        Put(Ksp2Install.PrepatchMarker, "generated");
        var plan = new InstallPlan();
        if (operation == "uninstall")
            plan.Uninstall();
        else if (operation == "rollback")
            plan.ApplyPatchFile(_fs.Path.Combine(_parent, "missing.patch"));
        else
        {
            if (operation == "repatch")
                plan.ApplyPatchFile(EmptyPatch());
            plan.RevertToStock();
        }

        if (operation == "rollback")
        {
            var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));
            Assert.That(failure!.RolledBack, Is.True);
        }
        else
            await Apply(plan);

        var folders = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*");
        Assert.That(folders, Has.Length.EqualTo(1));
        string recovery = folders.Single();
        Assert.That(_messages.Count(message => message.Contains(recovery, StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(_messages.Last(), Does.Contain(recovery));
        foreach (string path in loose)
        {
            Assert.That(_fs.File.Exists(At(path)), Is.False, path);
            Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(recovery, path)), Is.EqualTo(path));
        }
        Assert.That(_fs.Directory.GetFiles(recovery, "*", SearchOption.AllDirectories), Has.Length.EqualTo(loose.Length));
        foreach (string path in mods)
            Assert.That(_fs.File.ReadAllText(At(path)), Is.EqualTo(path));
        foreach (string path in settings)
        {
            if (operation == "uninstall")
                Assert.That(_fs.File.Exists(At(path)), Is.False);
            else
                Assert.That(_fs.File.ReadAllText(At(path)), Is.EqualTo(path));
        }
        Assert.That(_fs.File.ReadAllText(At("KSP2_x64_Data/StreamingAssets/stock.bundle")), Is.EqualTo("stock"));
        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
        Assert.That(_fs.File.Exists(_archive), Is.EqualTo(operation != "uninstall"));
    }

    [Test]
    public async Task LaterArrivalsAndRepeatedRebuildsDoNotOverwriteEarlierRecovery()
    {
        var plan = new InstallPlan();
        plan.RevertToStock();
        const string path = "Notes/my data.txt";
        _onRevert = () => Put(path, $"revision {_reverts}");

        await Apply(plan);
        await Apply(plan);

        var folders = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*");
        Assert.That(folders.Select(dir => _fs.File.ReadAllText(_fs.Path.Combine(dir, path))),
            Is.EquivalentTo(new[] { "revision 1", "revision 2" }));
        Assert.That(_fs.File.Exists(At(path)), Is.False);
    }

    [Test]
    public async Task CancelledBundleRevertReleasesTheReservationWithoutMovingAnything()
    {
        var plan = new InstallPlan();
        plan.Uninstall();
        Put("notes.txt", "personal file");
        var before = Snapshot();
        _onRevert = () => throw new OperationCanceledException();

        await Assert.CatchAsync<OperationCanceledException>(() => Apply(plan));

        Assert.That(_reverts, Is.EqualTo(1));
        Assert.That(Snapshot(), Is.EqualTo(before));
        Assert.That(_fs.Directory.GetDirectories(_parent, "Redux-preserved-*"), Is.Empty);
        Assert.That(_messages, Has.None.Contains("Redux-preserved-"));
    }

    [Test]
    public async Task ReadOnlyLooseFilesKeepTheirAttributes()
    {
        Put("My Folder/notes.txt", "do not edit");
        var note = _fs.FileInfo.New(At("My Folder/notes.txt"));
        note.IsReadOnly = true;
        try
        {
            var plan = new InstallPlan();
            plan.RevertToStock();
            await Apply(plan);
            var saved = _fs.Directory.EnumerateFiles(_parent, "notes.txt", SearchOption.AllDirectories).Single();
            Assert.That(saved, Does.Contain("Redux-preserved-"));
            Assert.That(_fs.FileInfo.New(saved).IsReadOnly, Is.True);
            Assert.That(_fs.File.ReadAllText(saved), Is.EqualTo("do not edit"));
        }
        finally
        {
            foreach (string path in _fs.Directory.EnumerateFiles(_parent, "notes.txt", SearchOption.AllDirectories))
                _fs.FileInfo.New(path).IsReadOnly = false;
        }
    }

    [Test]
    public async Task DeltaAndCleanRestoreDoNotCreateRecoveryFolders()
    {
        Put("notes.txt", "player");
        var delta = new InstallPlan();
        delta.ApplyPatchFile(EmptyPatch());
        await Apply(delta);
        Assert.That(_reads, Is.Zero);
        Assert.That(_fs.File.ReadAllText(At("notes.txt")), Is.EqualTo("player"));
        Assert.That(_fs.Directory.GetDirectories(_parent, "Redux-preserved-*"), Is.Empty);

        _fs.File.Delete(At("notes.txt"));
        var clean = new InstallPlan();
        clean.RevertToStock();
        await Apply(clean);
        Assert.That(_fs.Directory.GetDirectories(_parent, "Redux-preserved-*"), Is.Empty);
    }

    [TestCase("uninstall")]
    [TestCase("revert")]
    [TestCase("repatch")]
    [TestCase("interrupted")]
    public async Task BadEntryStopsOnceBeforeBundleRevertOrJournalMove(string operation)
    {
        var plan = new InstallPlan();
        if (operation == "interrupted")
        {
            _fs.File.Delete(_entry.ExePath);
            Put("UninstallTemp/Redux/Config/player.json", "parked settings");
            Put("UninstallTemp/Redux/BundleConversion/journal.json", "parked journal");
            plan.Uninstall(interruptedInstallationId: _entry.Id);
        }
        else if (operation == "uninstall")
            plan.Uninstall();
        else
        {
            if (operation == "repatch")
                plan.ApplyPatchFile(_fs.Path.Combine(_parent, "unused.patch"));
            plan.RevertToStock();
        }
        DamageLastEntry();
        var before = Snapshot();
        var failure = await Assert.CatchAsync(() => Apply(plan));
        Assert.Multiple(() =>
        {
            Assert.That(_reads, Is.EqualTo(1));
            Assert.That(_reverts, Is.Zero);
            Assert.That(Snapshot(), Is.EqualTo(before));
            Assert.That(failure, Is.InstanceOf<InvalidDataException>());
            Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(_archive).And.Contain("Steam").And.Contain("Epic"));
            Assert.That(failure!.UserMessage(), Does.Contain("personal files").And.Not.Contains("try Uninstall"));
            Assert.That(_messages, Has.None.Contains("rollback failed"));
        });
    }

    [Test]
    public async Task TruncatedDirectoryGivesTheSameRecoveryRouteWithoutReadingEntries()
    {
        using (var stream = _fs.File.OpenWrite(_archive))
            stream.SetLength(stream.Length - 10);
        var before = Snapshot();
        var plan = new InstallPlan();
        plan.RevertToStock();

        var failure = await Assert.ThrowsAsync<IOException>(() => Apply(plan));

        Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(_archive).And.Contain("Steam").And.Contain("Epic"));
        Assert.That(failure!.UserMessage(), Does.Contain("personal files").And.Not.Contains("try Uninstall"));
        Assert.That(_reads, Is.Zero);
        Assert.That(_reverts, Is.Zero);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public async Task CancellationWhileCheckingTheZipLeavesTheInstallationAlone()
    {
        var plan = new InstallPlan();
        plan.Uninstall();
        using var stop = new CancellationTokenSource();
        _onOpen = stop.Cancel;
        var before = Snapshot();

        await Assert.CatchAsync<OperationCanceledException>(() => Apply(plan, stop.Token));

        Assert.That(_reads, Is.EqualTo(1));
        Assert.That(_reverts, Is.Zero);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public async Task SuccessfulUninstallUsesOneCheckedArchiveAndRevertsBeforeExtraction()
    {
        var plan = new InstallPlan();
        plan.Uninstall();
        int readsBeforeRevert = 0;
        _onRevert = () =>
        {
            readsBeforeRevert = _reads;
            Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("current game"));
        };

        await Apply(plan);

        Assert.That(readsBeforeRevert, Is.EqualTo(1));
        Assert.That(_reads, Is.EqualTo(1));
        Assert.That(_reverts, Is.EqualTo(1));
        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
        Assert.That(_fs.File.Exists(_archive), Is.False);
    }

    [Test]
    public async Task FailedPatchRetainsBothErrorsWithoutRecommendingTheBrokenBackup()
    {
        var plan = new InstallPlan();
        plan.ApplyPatchFile(_fs.Path.Combine(_parent, "missing.patch"));
        DamageLastEntry();
        var before = Snapshot();

        var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));

        Assert.That(failure!.RolledBack, Is.False);
        Assert.That(failure.Message, Does.Contain("missing.patch").And.Contain(_archive).And.Not.Contains("try Uninstall"));
        Assert.That(_reads, Is.EqualTo(1));
        Assert.That(_reverts, Is.Zero);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }
}
