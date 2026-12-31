using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Common.Patching;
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
        // The recovery guard rejects path aliases, including the /var symlink on macOS.
        string temp = _fs.Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal))
            temp = "/private" + temp;
        _parent = _fs.Path.Combine(temp, $"redux-restore-{Guid.NewGuid():N}");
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

    private string PatchFile(string name, string? contents)
    {
        string path = _fs.Path.Combine(_parent, $"{Guid.NewGuid():N}.patch");
        using var stream = _fs.File.Create(path);
        using var patch = new ZipArchive(stream, ZipArchiveMode.Create);
        var operation = new PatchOperation { FileName = name, Action = PatchOperation.PatchAction.Remove };
        if (contents != null)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(contents);
            using var payload = patch.CreateEntry(name).Open();
            payload.Write(bytes);
            operation = operation with { Action = PatchOperation.PatchAction.Add, FinalHash = SHA256.HashData(bytes) };
        }
        using var manifest = patch.CreateEntry("manifest.json").Open();
        JsonSerializer.Serialize(manifest, new PatchManifest { Operations = [operation] });
        return path;
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RemovingDirectoryAfterRollupPreservesPersonalFilesAndClearsEarlierPatchOutput(bool earlierOutput)
    {
        string folder = earlierOutput ? "Extras" : ".git";
        string note = folder + (earlierOutput ? "/notes.txt" : "/HEAD");
        Put(note, "personal");
        _fs.Directory.CreateDirectory(At(folder + "/objects/info"));
        var plan = new InstallPlan();
        plan.ApplyPatchFile(PatchFile(folder, null));
        if (earlierOutput)
            plan.ApplyPatchFile(PatchFile(folder + "/helper.dat", "rollup"));

        await Apply(plan);

        Assert.That(_fs.Directory.Exists(At(folder)), Is.False);
        string copy = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(copy, note)), Is.EqualTo("personal"));
        Assert.That(_fs.Directory.GetFiles(copy, "*", SearchOption.AllDirectories), Has.Length.EqualTo(1));
    }

    [TestCase("Mods/Player/config.ini", "Mods/Player")]
    [TestCase("GameData/Mods/Player/config.ini", "GameData")]
    [TestCase("scripts/Player.lua", "scripts/Player.lua")]
    [TestCase("BepInEx/plugins/player.dll", "BepInEx")]
    public async Task ExplicitPatchConflictWithModFolderPreservesThePlayerFile(string file, string target)
    {
        Put(file, "personal");
        var plan = new InstallPlan();
        plan.ApplyPatchFile(PatchFile(target, file == target ? "replacement" : null));

        await Apply(plan);

        string copy = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(copy, file)), Is.EqualTo("personal"));
    }

    [Test]
    public async Task FileCreatedBetweenPatchesIsProtectedBeforeTheSecondWrite()
    {
        const string name = "notes.txt";
        var plan = new InstallPlan();
        plan.ApplyPatchFile(PatchFile(name, "payload"));
        plan.ApplyPatchFile(PatchFile(name, "first"));

        await _service.ApplyToFolder(plan, _root, _ => { }, (_, _) => { }, (step, _) =>
        {
            if (step == 1)
                Put(name, "new notes");
        }, CancellationToken.None);

        Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("payload"));
        string copy = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(copy, name)), Is.EqualTo("new notes"));
    }

    [TestCase("steam_appid.txt", true)]
    [TestCase("old-helper.exe", false)]
    [TestCase("KSP2_x64_Data/Managed/tool.deps.json", false)]
    [TestCase("Redux/Addressables/a.bundle", true)]
    public async Task LaterRestoreRetiresUnchangedPatchOutputsAcrossPlans(string name, bool uninstall)
    {
        var first = new InstallPlan();
        first.ApplyPatchFile(PatchFile(name, "first"));
        await Apply(first);
        var delta = new InstallPlan();
        delta.ApplyPatchFile(PatchFile("other.dat", "second"));
        await Apply(delta);
        Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("first"));
        Assert.That(_fs.File.ReadAllText(At("other.dat")), Is.EqualTo("second"));

        var next = new InstallPlan();
        if (uninstall)
            next.Uninstall();
        else
            next.RevertToStock();
        await Apply(next);

        Assert.That(_fs.File.Exists(At(name)), Is.False, name);
        Assert.That(_fs.File.Exists(At("other.dat")), Is.False);
        Assert.That(_fs.Directory.GetDirectories(_parent, "Redux-preserved-*"), Is.Empty);
    }

    [TestCase("player.dat")]
    [TestCase("Redux/Addressables/file.bundle")]
    public async Task LaterRestoreKeepsPlayerEditsToPatchOutputs(string name)
    {
        var first = new InstallPlan();
        first.ApplyPatchFile(PatchFile(name, "payload"));
        await Apply(first);
        Put(name, "player edit");
        var next = new InstallPlan();
        next.Uninstall();
        await Apply(next);

        var file = _fs.Directory.GetFiles(_parent, _fs.Path.GetFileName(name), SearchOption.AllDirectories).Single();
        Assert.That(_fs.File.ReadAllText(file), Is.EqualTo("player edit"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingOrDamagedPatchHistoryNeverAuthorizesRemovingLooseFiles(bool damaged)
    {
        const string name = "third-party.dat";
        var first = new InstallPlan();
        first.ApplyPatchFile(PatchFile(name, "contents"));
        await Apply(first);
        if (damaged)
        {
            var index = _fs.Directory.GetFiles(_fs.Path.Combine(_parent, "storage"), "legacy-patch-*.json").Single();
            _fs.File.WriteAllText(index, "{");
        }
        else
        {
            using var zip = new ZipArchive(_fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update);
            zip.CreateEntry("from-different-backup.txt");
        }

        var next = new InstallPlan();
        next.Uninstall();
        await Apply(next);

        Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("contents"));
        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
    }

    [TestCase("scripts/flight.lua")]
    [TestCase("Mods/old/plugin.cfg")]
    [TestCase("KSP2_x64_Data/Mods/user/flight.lua")]
    [TestCase("BepInEx/settings.cfg")]
    [TestCase("notes.txt")]
    public async Task CancellationBetweenPatchesRestoresPersonalFilesAtTheirOriginalLocation(string name)
    {
        Put(name, "personal");
        var plan = new InstallPlan();
        plan.ApplyPatchFile(EmptyPatch());
        plan.ApplyPatchFile(PatchFile(name, "payload"));
        using var cancel = new CancellationTokenSource();
        await Assert.CatchAsync<OperationCanceledException>(() => _service.ApplyToFolder(plan, _root,
            _ => { }, (_, _) => { }, (step, _) =>
            {
                if (step == 1)
                    cancel.Cancel();
            }, cancel.Token));

        Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("personal"));
        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
    }

    [Test]
    public async Task RemovingAPatchFolderForgetsItsFormerOutputs()
    {
        const string name = "extras/flight.txt";
        var first = new InstallPlan();
        first.ApplyPatchFile(PatchFile(name, "common text"));
        await Apply(first);
        var delta = new InstallPlan();
        delta.ApplyPatchFile(PatchFile("extras", null));
        await Apply(delta);
        Assert.That(_fs.Directory.Exists(At("extras")), Is.False);
        Put(name, "common text");

        var next = new InstallPlan();
        next.Uninstall();
        await Apply(next);
        Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("common text"));
    }

    [TestCase("scripts/plugin.lua", "scripts/old.lua")]
    [TestCase("GameData/Mods/example.dll", "GameData/Mods/settings.ini")]
    [TestCase("Redux/Config/player.cfg", null)]
    [TestCase("Redux/config.json", null)]
    [TestCase("feature_defaults.cfg", null)]
    [TestCase("disabled_plugins.cfg", null)]
    [TestCase("KSP2_x64_Data/StreamingAssets/player.json", null)]
    [TestCase("KSP2_x64_Data/StreamingAssets/EntityScenes/player.bin", null)]
    public async Task RollbackRestoresTheOriginalBeforeParkingSettingsAndMods(string file, string? archived)
    {
        if (archived != null)
        {
            using var zip = new ZipArchive(_fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update);
            using var old = zip.CreateEntry(archived).Open();
            old.Write("old mod"u8);
            Put(archived, "edited");
        }
        Put(file, "personal");
        var plan = new InstallPlan();
        plan.ApplyPatchFile(_fs.Path.Combine(_parent, "missing.patch"));
        plan.ApplyPatchFile(PatchFile(file, "patch"));
        var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));
        Assert.That(failure!.RolledBack, Is.True);
        Assert.That(_fs.File.ReadAllText(At(file)), Is.EqualTo("personal"));
        if (archived != null)
            Assert.That(_fs.File.ReadAllText(At(archived)), Is.EqualTo("edited"));
    }

    [TestCase("tools", false)]
    [TestCase("tools", true)]
    [TestCase("Mods/example", true)]
    [TestCase("scripts/flight", true)]
    public async Task ReplacingAFileWithADirectoryTracksTheNewChildren(string path, bool rollback)
    {
        string child = $"{path}/sub/helper.dat";
        Put(path, "player file");
        string before = _fs.Path.Combine(_parent, "before");
        string after = _fs.Path.Combine(_parent, "after");
        _fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(_fs.Path.Combine(before, path))!);
        _fs.File.WriteAllText(_fs.Path.Combine(before, path), "player file");
        _fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(_fs.Path.Combine(after, child))!);
        _fs.File.WriteAllText(_fs.Path.Combine(after, child), "patch file");
        string patch = _fs.Path.Combine(_parent, "replacement.patch");
        Ksp2Patch.FromDiff(_fs, patch, before, after, checkRemovals: true).Dispose();
        var plan = new InstallPlan();
        if (rollback)
            plan.ApplyPatchFile(_fs.Path.Combine(_parent, "missing.patch"));
        plan.ApplyPatchFile(patch);
        if (rollback)
        {
            var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));
            Assert.That(failure!.RolledBack, Is.True);
            Assert.That(_fs.File.ReadAllText(At(path)), Is.EqualTo("player file"));
        }
        else
        {
            await Apply(plan);
            Assert.That(_fs.File.ReadAllText(At(child)), Is.EqualTo("patch file"));
            var next = new InstallPlan();
            next.Uninstall();
            await Apply(next);
        }
        Assert.That(_fs.File.Exists(At(child)), Is.False);
    }

    [TestCase("notes.txt", false)]
    [TestCase("Mods/pilot/my.cfg", true)]
    [TestCase("Redux/Addressables/old.bundle", false)]
    public async Task UnusableRollbackArchiveDoesNotLeaveAnUnwrittenReplacementMissing(string file, bool corruptBackup)
    {
        if (corruptBackup)
            DamageLastEntry();
        else
            _fs.File.Delete(_archive);
        Put(file, "prior");
        string path = PatchFile(file, "replacement");
        using (var zip = new ZipArchive(_fs.File.Open(path, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update))
        {
            zip.GetEntry(file)!.Delete();
            using var damaged = zip.CreateEntry(file).Open();
            damaged.Write("bad data"u8);
        }
        var plan = new InstallPlan();
        plan.ApplyPatchFile(path);
        var failure = await Assert.CatchAsync<Exception>(() => Apply(plan));
        Assert.That(failure!.ToString(), Does.Contain("does not match expected hash"));
        Assert.That(_fs.File.ReadAllText(At(file)), Is.EqualTo("prior"));
    }

    private string Delta(string? before, string? after)
    {
        string directory = _fs.Path.Combine(_parent, Guid.NewGuid().ToString("N"));
        string prior = _fs.Path.Combine(directory, "prior");
        string next = _fs.Path.Combine(directory, "next");
        WriteTree(prior, before, "prior");
        WriteTree(next, after, "replacement");
        string patch = _fs.Path.Combine(directory, "assets.patch");
        Ksp2Patch.FromDiff(_fs, patch, prior, next, checkRemovals: true).Dispose();
        return patch;

        void WriteTree(string root, string? relative, string text)
        {
            // Keep the surrounding tree present so the diff removes only the intended item.
            string audio = _fs.Path.Combine(root, "KSP2_x64_Data", "StreamingAssets", "Audio");
            _fs.Directory.CreateDirectory(audio);
            _fs.File.WriteAllText(_fs.Path.Combine(audio, "retained.bnk"), "unchanged");
            if (relative is null)
                return;
            string path = _fs.Path.Combine(root, relative.Replace('/', _fs.Path.DirectorySeparatorChar));
            _fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(path)!);
            _fs.File.WriteAllText(path, text);
        }
    }

    [TestCase("ReduxSDK/linked-addressables-build.json", false)]
    [TestCase("ReduxSDK/linked-addressables-build.json", true)]
    [TestCase("EntityScenes/scene.entities", false)]
    [TestCase("EntityScenes/scene.entities", true)]
    public async Task AnOlderSnapshotCannotAddGeneratedFilesToTheStockBackup(string suffix, bool rollback)
    {
        string path = $"KSP2_x64_Data/StreamingAssets/{suffix}";
        Put(path, "prior");
        var delta = new InstallPlan();
        if (rollback)
            delta.ApplyPatchFile(_fs.Path.Combine(_parent, "missing.patch"));
        delta.ApplyPatchFile(Delta(path, path));
        if (rollback)
        {
            var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(delta));
            Assert.That(failure!.RolledBack, Is.True);
        }
        else
        {
            await Apply(delta);
            Assert.That(_fs.File.ReadAllText(At(path)), Is.EqualTo("replacement"));
            var uninstall = new InstallPlan();
            uninstall.Uninstall();
            await Apply(uninstall);
        }
        Assert.That(_fs.File.Exists(At(path)), Is.False);
        AssertPreserved(path, "prior");
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task StreamingDeltaKeepsTheOriginalShapeAndPreservesLaterAdditions(bool originalFile, bool remove)
    {
        const string path = "KSP2_x64_Data/StreamingAssets/Audio/Format";
        string original = originalFile ? path : path + "/original.bnk";
        string output = originalFile ? path + "/new.bnk" : path;
        string player = originalFile ? path + "/custom.bnk" : path;
        Put(original, "prior");
        var delta = new InstallPlan();
        delta.ApplyPatchFile(Delta(original, output));
        await Apply(delta);
        Assert.That(_fs.File.ReadAllText(At(output)), Is.EqualTo("replacement"));
        Put(player, "personal");
        if (remove)
        {
            var next = new InstallPlan();
            next.ApplyPatchFile(Delta(output, null));
            await Apply(next);
        }
        var state = new InstallationStateService(_fs, new ZipFileService(_fs));
        Assert.That(state.Inspect(_root).LegacyMutationBlockReason, Is.Null);
        var uninstall = new InstallPlan();
        uninstall.Uninstall();
        await Apply(uninstall);
        Assert.That(_fs.File.ReadAllText(At(original)), Is.EqualTo("prior"));
        Assert.That(_fs.File.Exists(At(output)), Is.False);
        AssertPreserved(player, "personal");
    }

    private void AssertPreserved(string name, string contents)
    {
        string saved = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*")
            .Single(folder => _fs.File.Exists(_fs.Path.Combine(folder, name)));
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(saved, name)), Is.EqualTo(contents));
        Assert.That(_messages, Has.Some.Contains(saved));
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public async Task FailedRemovalKeepsEarlierPatchOwnershipUntilRestored(bool retry)
    {
        const string name = "steam_appid.txt";
        var first = new InstallPlan();
        first.ApplyPatchFile(PatchFile(name, "earlier release"));
        await Apply(first);
        var removal = new InstallPlan();
        removal.ApplyPatchFile(PatchFile(name, null));
        using var locked = _fs.File.Open(At(name), FileMode.Open, FileAccess.Read, FileShare.Read);
        _onOpen = () =>
        {
            locked.Dispose();
            if (retry)
                throw new IOException("Temporarily unavailable backup");
        };
        var failed = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(removal));
        Assert.That(failed!.RolledBack, Is.EqualTo(!retry));
        if (retry)
        {
            _onOpen = null;
            var uninstall = new InstallPlan();
            uninstall.Uninstall();
            await Apply(uninstall);
        }
        Assert.That(_fs.File.Exists(At(name)), Is.False);
    }

    [Test]
    public async Task WindowsBackupRestoresTheAssemblyAndPreservesAChangedStreamingFile()
    {
        const string assembly = "KSP2_x64_Data/Managed/Assembly-CSharp.dll";
        const string audio = "KSP2_x64_Data/StreamingAssets/Audio/Bank.bnk";
        Put(audio, "personal");
        using (var zip = new ZipArchive(_fs.File.Create(_archive), ZipArchiveMode.Create))
        {
            using (var game = zip.CreateEntry(Ksp2Install.KSP2_EXE_NAME).Open())
                game.Write("original game"u8);
            using (var code = zip.CreateEntry(assembly.Replace('/', '\\')).Open())
                code.Write("original code"u8);
            using var bank = zip.CreateEntry(audio.Replace('/', '\\')).Open();
            bank.Write("original audio"u8);
        }
        var uninstall = new InstallPlan();
        uninstall.Uninstall();
        await Apply(uninstall);
        Assert.That(_fs.File.ReadAllText(At(assembly)), Is.EqualTo("original code"));
        Assert.That(_fs.File.ReadAllText(At(audio)), Is.EqualTo("original audio"));
        AssertPreserved(audio, "personal");
    }

    [TestCase("added")]
    [TestCase("removed")]
    [TestCase("modified")]
    public async Task UninstallUndoesChangesToStreamingFilesOutsideTheUsualBackup(string change)
    {
        const string name = "KSP2_x64_Data/StreamingAssets/Audio/Bank.bin";
        const string other = "KSP2_x64_Data/StreamingAssets/Audio/unrelated.bin";
        Put(other, "leave alone");
        string input = _fs.Path.Combine(_parent, "prior");
        string output = _fs.Path.Combine(_parent, "result");
        foreach (string root in new[] { input, output })
            _fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(_fs.Path.Combine(root, name))!);
        if (change != "added")
        {
            Put(name, "prior");
            _fs.File.WriteAllText(_fs.Path.Combine(input, name), "prior");
        }
        if (change != "removed")
            _fs.File.WriteAllText(_fs.Path.Combine(output, name), "replacement");
        string patch = _fs.Path.Combine(_parent, "assets.patch");
        Ksp2Patch.FromDiff(_fs, patch, input, output, checkRemovals: true).Dispose();
        var plan = new InstallPlan();
        plan.ApplyPatchFile(patch);
        await Apply(plan);
        Assert.That(_fs.File.Exists(At(name)), Is.EqualTo(change != "removed"));
        if (change != "removed")
            Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("replacement"));
        var uninstall = new InstallPlan();
        uninstall.Uninstall();
        await Apply(uninstall);
        Assert.That(_fs.File.Exists(At(name)), Is.EqualTo(change != "added"));
        if (change != "added")
            Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("prior"));
        Assert.That(_fs.File.ReadAllText(At(other)), Is.EqualTo("leave alone"));
    }

    [TestCase("UnityPlayer.dll")]
    [TestCase("KSP2_x64_Data/globalgamemanagers")]
    public async Task BackupMissingTheLiveUnityRuntimeStopsBeforeBundleRevert(string runtime)
    {
        Put(runtime, "current runtime");
        var before = Snapshot();
        var uninstall = new InstallPlan();
        uninstall.Uninstall();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(uninstall));
        Assert.That(error!.Message, Does.Contain(runtime));
        Assert.That(_reverts, Is.Zero);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public async Task BackupAssemblySpellingFollowsTheInstallationFileSystem()
    {
        const string assembly = "KSP2_x64_Data/Managed/Assembly-CSharp.dll";
        if (!_fs.File.Exists(At(assembly.ToLowerInvariant())))
            Assert.Ignore("This installation distinguishes case.");
        using (var zip = new ZipArchive(_fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update))
        {
            zip.GetEntry(assembly)!.Delete();
            using var code = zip.CreateEntry("KSP2_x64_Data/Managed/assembly-csharp.dll").Open();
            code.Write("original code"u8);
        }
        var uninstall = new InstallPlan();
        uninstall.Uninstall();
        await Apply(uninstall);
        Assert.That(_fs.File.ReadAllText(At(assembly)), Is.EqualTo("original code"));
    }

    [TestCase("Mods", true)]
    [TestCase("Mods", false)]
    [TestCase("Redux/Config", true)]
    [TestCase("scripts", true)]
    public async Task RecoveringParkedDirectoriesProtectsFilesAddedAfterTheInterruption(string directory, bool parked)
    {
        using (var zip = new ZipArchive(_fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update))
        {
            using var old = zip.CreateEntry($"{directory}/old.cfg").Open();
            old.Write("archived"u8);
        }
        _fs.File.Delete(_entry.ExePath);
        _fs.Directory.CreateDirectory(At("UninstallTemp/Missing/Redux/BundleConversion"));
        if (parked)
            Put($"UninstallTemp/{directory}/parked.cfg", "parked");
        else
            _fs.Directory.CreateDirectory(At($"UninstallTemp/Missing/{directory}"));
        if (directory != "Redux/Config")
            Put("UninstallTemp/Redux/Config/player.cfg", "settings");
        Put($"{directory}/new.cfg", "added since interruption");
        Put($"{directory}/old.cfg", "archived");
        var plan = new InstallPlan();
        plan.Uninstall(keepConfig: true, interruptedInstallationId: _entry.Id);
        await Apply(plan);
        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
        if (parked)
            Assert.That(_fs.File.ReadAllText(At($"{directory}/parked.cfg")), Is.EqualTo("parked"));
        string saved = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(saved, directory, "new.cfg")), Is.EqualTo("added since interruption"));
        Assert.That(_fs.File.Exists(_fs.Path.Combine(saved, directory, "old.cfg")), Is.False);
        Assert.That(_messages.Last(), Does.Contain(saved));
    }

    [TestCase("repatch")]
    [TestCase("revert")]
    [TestCase("uninstall")]
    [TestCase("rollback")]
    public async Task PersonalFilesStayInPlaceAndStaleGameFilesStayRecoverable(string operation)
    {
        string[] loose =
        [
            "player-notes.txt", "Screenshots/Old/Screenshot-1.txt", "KSP2_x64_Data/Managed/LongLived.old.txt",
            "Old Tools/My Tool.exe", "My files/backup.bin", "screenshots/Flight.png", "KSP2_x64_Data/Managed/notes.md"
        ];
        string[] stale =
        [
            "KSP2_x64_Data/Managed/OldPlugin.dll", "Redux/Other/personal.bin", "KSP2_x64_Data/StreamingAssets/ReduxSDK/extra.txt",
            "OldLoader.dll", "KSP2_x64_Data/Plugins/OldLoader.dll", "D3D12/D3D12Core.dll", "Redux/Addressables/old.bundle",
            "pm_cache/old.cache"
        ];
        string[] mods = ["Mods/user.cfg", "BepInEx/plugins/tool.dll", "scripts/live.lua", "GameData/Mods/a.cfg", "KSP2_x64_Data/Mods/b.cfg"];
        string[] settings = ["Redux/Config/old.json", "Redux/config.json", "feature_defaults.cfg", "disabled_plugins.cfg"];
        foreach (var path in loose.Concat(stale).Concat(mods).Concat(settings))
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
        foreach (string path in stale)
        {
            Assert.That(_fs.File.Exists(At(path)), Is.False, path);
            Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(recovery, path)), Is.EqualTo(path));
        }
        Assert.That(_fs.Directory.GetFiles(recovery, "*", SearchOption.AllDirectories), Has.Length.EqualTo(stale.Length));
        foreach (string path in loose.Concat(mods))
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
        const string path = "KSP2_x64_Data/Managed/OldPlugin.dll";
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
        Put("OldLoader.dll", "personal file");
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
            Assert.That(saved, Is.EqualTo(At("My Folder/notes.txt")));
            Assert.That(_fs.Directory.GetDirectories(_parent, "Redux-preserved-*"), Is.Empty);
            Assert.That(_fs.FileInfo.New(saved).IsReadOnly, Is.True);
            Assert.That(_fs.File.ReadAllText(saved), Is.EqualTo("do not edit"));
        }
        finally
        {
            foreach (string path in _fs.Directory.EnumerateFiles(_parent, "notes.txt", SearchOption.AllDirectories))
                _fs.FileInfo.New(path).IsReadOnly = false;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ReinstallKeepsLooseFilesExceptWhereThePatchNeedsThePath(bool withBackup)
    {
        const string nested = "Redux/Other/player-notes.txt";
        const string notice = "KSP2_x64_Data/Plugins/Steamworks.NET.txt";
        if (!withBackup)
            _fs.File.Delete(_archive);
        else
        {
            using var zip = new ZipArchive(_fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update);
            using (var writer = new StreamWriter(zip.CreateEntry(nested).Open()))
                writer.Write("player " + nested);
            using var license = new StreamWriter(zip.CreateEntry(notice).Open());
            license.Write("stock notice");
        }
        Put(notice, "stock notice");
        string[] conflicts =
        [
            "notes.txt", "notes.txt.newtemp", "My Folder/personal.txt", "newFolder", "old stuff/keep.dat", nested
        ];
        foreach (string file in conflicts)
            Put(file, "player " + file);
        Put("notes.txt.other", "not a collision");
        Put("other folder/a.txt", "leave this here");
        string path = _fs.Path.Combine(_parent, "reinstall.patch");
        using (var stream = _fs.File.Create(path))
        using (var patch = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            var operations = new List<PatchOperation>();
            foreach (string target in new[] { "notes.txt", "My Folder", "newFolder/game.dat", nested })
            {
                using var data = patch.CreateEntry(target).Open();
                data.Write("new game"u8);
                operations.Add(new PatchOperation
                {
                    FileName = target, Action = PatchOperation.PatchAction.Add, FinalHash = SHA256.HashData("new game"u8)
                });
            }
            operations.Add(new PatchOperation { FileName = "old stuff", Action = PatchOperation.PatchAction.Remove });
            operations.Add(new PatchOperation { FileName = notice, Action = PatchOperation.PatchAction.Remove });
            using var manifest = patch.CreateEntry("manifest.json").Open();
            JsonSerializer.Serialize(manifest, new PatchManifest { Operations = operations });
        }
        var plan = new InstallPlan();
        plan.ApplyPatchFile(path);
        plan.RevertToStock();
        await Apply(plan);

        Assert.That(_fs.File.ReadAllText(At("notes.txt")), Is.EqualTo("new game"));
        Assert.That(_fs.File.ReadAllText(At("newFolder/game.dat")), Is.EqualTo("new game"));
        Assert.That(_fs.File.ReadAllText(At(nested)), Is.EqualTo("new game"));
        Assert.That(_fs.File.ReadAllText(At("My Folder")), Is.EqualTo("new game"));
        Assert.That(_fs.File.ReadAllText(At("notes.txt.other")), Is.EqualTo("not a collision"));
        Assert.That(_fs.File.ReadAllText(At("other folder/a.txt")), Is.EqualTo("leave this here"));
        string folder = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.Exists(At(notice)), Is.False);
        Assert.That(_fs.File.Exists(_fs.Path.Combine(folder, notice)), Is.False);
        foreach (string file in conflicts)
            Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(folder, file)), Is.EqualTo("player " + file));
        Assert.That(_messages.Last(), Does.Contain(folder));
    }

    [TestCase("Photos/flight.bin")]
    [TestCase("KSP2_x64_Data/Personal/test-flight.png")]
    [TestCase("Redux/Other/player-notes.txt")]
    [TestCase("KSP2_x64_Data/Plugins/personal.txt")]
    [TestCase("KSP2_x64_Data/Managed/LocallyBuiltMod.dll")]
    [TestCase("KSP2_x64_Data/Plugins/x86_64/PersonalPlugin.dll")]
    public async Task AnUnchangedFileAlreadyInTheBackupDoesNotCreateARecoveryFolder(string relative)
    {
        Put(relative, "personal");
        using (var zip = new ZipArchive(_fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update))
        {
            using var output = zip.CreateEntry(relative).Open();
            output.Write("personal"u8);
        }
        var plan = new InstallPlan();
        plan.RevertToStock();
        await Apply(plan);
        Assert.That(_fs.File.ReadAllText(At(relative)), Is.EqualTo("personal"));
        Assert.That(_fs.Directory.GetDirectories(_parent, "Redux-preserved-*"), Is.Empty);

        Put(relative, "modified");
        await Apply(plan);
        Assert.That(_fs.File.ReadAllText(At(relative)), Is.EqualTo("personal"));
        string folder = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(folder, relative)), Is.EqualTo("modified"));
    }

    [Test]
    public async Task BackupPathCollisionsPreserveNewerFilesAndDoNotBlockRestoringTheGame()
    {
        using (var zip = new ZipArchive(_fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update))
        {
            foreach (string name in new[] { "Notes.txt", "Folder/File.txt", "Document" })
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write("original"u8);
            }
        }
        Put("Notes.txt", "newer");
        Put("Folder", "new file");
        Put("Document/File.txt", "new document");
        Put("Folder-old/safe.dat", "unchanged");
        var plan = new InstallPlan();
        plan.Uninstall();
        await Apply(plan);

        Assert.That(_fs.File.ReadAllText(At("Folder/File.txt")), Is.EqualTo("original"));
        Assert.That(_fs.File.ReadAllText(At("Document")), Is.EqualTo("original"));
        Assert.That(_fs.File.ReadAllText(At("Folder-old/safe.dat")), Is.EqualTo("unchanged"));
        string folder = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(folder, "Folder")), Is.EqualTo("new file"));
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(folder, "Document/File.txt")), Is.EqualTo("new document"));
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(folder, "Notes.txt")), Is.EqualTo("newer"));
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

    [TestCase(null, false, Ksp2Install.KSP2_EXE_NAME)]
    [TestCase("KSP2_x64_Data/Managed/Assembly-CSharp.dll", true, Ksp2Install.KSP2_EXE_NAME)]
    [TestCase(Ksp2Install.KSP2_EXE_NAME, false, Ksp2Install.KSP2_EXE_NAME)]
    [TestCase(Ksp2Install.KSP2_EXE_NAME, true, "Assembly-CSharp.dll")]
    public async Task AnIncompleteBackupStopsBeforeReverting(string? onlyEntry, bool hasContents, string missing)
    {
        using (var stream = _fs.File.Create(_archive))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            if (onlyEntry is not null)
            {
                using var entry = zip.CreateEntry(onlyEntry).Open();
                if (hasContents)
                    entry.Write("original code"u8);
            }
        }
        Put("Redux/BundleConversion/journal.json", "current journal");
        var before = Snapshot();
        var plan = new InstallPlan();
        plan.Uninstall();

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(plan));

        Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(_archive).And.Contain(missing));
        Assert.That(_reads, Is.EqualTo(1));
        Assert.That(_reverts, Is.Zero);
        Assert.That(Snapshot(), Is.EqualTo(before));
        Assert.That(_fs.Directory.GetDirectories(_parent, "Redux-preserved-*"), Is.Empty);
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

    [TestCase("pm_summary.log")]
    [TestCase("Screenshots/flight.png")]
    [TestCase("GameData/personal/notes.txt")]
    public async Task InterruptedRepatchCanResumeWithRetainedFiles(string loose)
    {
        Put(loose, "my flight");
        _fs.File.Delete(_entry.ExePath);
        // The repatch has parked the settings, recorded a missing folder and
        // removed the executable. The original ZIP has not yet been extracted.
        Put("UninstallTemp/Redux/Config/player.json", "parked settings");
        _fs.Directory.CreateDirectory(At("UninstallTemp/Missing/Redux/BundleConversion"));
        Assert.That(CacheService.InterruptedRestoreRoot(_fs, _entry.ExePath), Is.EqualTo(_root));
        var plan = new InstallPlan();
        plan.Uninstall(keepConfig: true, interruptedInstallationId: _entry.Id);

        await Apply(plan);

        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
        Assert.That(_fs.File.ReadAllText(At(loose)), Is.EqualTo("my flight"));
        Assert.That(_fs.File.ReadAllText(At("Redux/Config/player.json")), Is.EqualTo("parked settings"));
        Assert.That(_fs.Directory.Exists(At("UninstallTemp")), Is.False);
        Assert.That(_fs.File.Exists(_archive), Is.False);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task FailedPatchChainRestoresLooseInputsAndRemovesOnlyItsOwnOutputs(bool hadCopy, bool delta)
    {
        const string added = "steam_appid.txt";
        const string patched = "compatibility.bin";
        const string removed = "data/obsolete.txt";
        if (hadCopy)
            Put(added, "player copy");
        Put(patched, "right input xyz");
        Put(removed, "original input");
        Put("photos/flight.txt", "unrelated");

        string source = _fs.Path.Combine(_parent, "before");
        string target = _fs.Path.Combine(_parent, "after");
        _fs.Directory.CreateDirectory(_fs.Path.Combine(source, "data"));
        _fs.Directory.CreateDirectory(target);
        _fs.File.WriteAllText(_fs.Path.Combine(source, patched), "right input xyz");
        _fs.File.WriteAllText(_fs.Path.Combine(source, removed), "original input");
        _fs.File.WriteAllText(_fs.Path.Combine(target, patched), "right output abc");
        _fs.File.WriteAllText(_fs.Path.Combine(target, added), "patch supplied");
        string path = _fs.Path.Combine(_parent, "first.patch");
        Ksp2Patch.FromDiff(_fs, path, source, target, checkRemovals: true).Dispose();
        var plan = new InstallPlan();
        plan.ApplyPatchFile(_fs.Path.Combine(_parent, "missing.patch"));
        plan.ApplyPatchFile(path);
        if (!delta)
            plan.RevertToStock();
        bool patchedOnce = false;
        _onOpen = () =>
        {
            if (_reads != (delta ? 1 : 2)) return;
            patchedOnce = _fs.File.ReadAllText(At(added)) == "patch supplied" &&
                _fs.File.ReadAllText(At(patched)) == "right output abc" && !_fs.File.Exists(At(removed));
        };

        var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));

        Assert.That(failure!.RolledBack, Is.True);
        Assert.That(failure.Message, Does.Contain("missing.patch"));
        Assert.That(patchedOnce, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(_fs.File.Exists(At(added)), Is.EqualTo(hadCopy));
            if (hadCopy)
                Assert.That(_fs.File.ReadAllText(At(added)), Is.EqualTo("player copy"));
            Assert.That(_fs.File.ReadAllText(At(patched)), Is.EqualTo("right input xyz"));
            Assert.That(_fs.File.Exists(At(removed)) && _fs.File.ReadAllText(At(removed)) == "original input", Is.True);
            Assert.That(_fs.File.ReadAllText(At("photos/flight.txt")), Is.EqualTo("unrelated"));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RollbackOnlyRemovesCompletedSwapsThatStillMatchThePatch(bool edited)
        => await CheckFailedPatchAsync(edited, retry: false);

    [Test]
    public async Task UninstallAfterBlockedRollbackStillRecognizesPartialPatchWrites()
        => await CheckFailedPatchAsync(edited: false, retry: true);

    private async Task CheckFailedPatchAsync(bool edited, bool retry)
    {
        const string name = "steam_appid.txt";
        Put(name, "original");
        string path = _fs.Path.Combine(_parent, "partial.patch");
        using (var stream = _fs.File.Create(path))
        using (var patch = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var data = patch.CreateEntry(name).Open())
                data.Write("patch output"u8);
            using var manifest = patch.CreateEntry("manifest.json").Open();
            JsonSerializer.Serialize(manifest, new PatchManifest
            {
                Operations =
                [
                    new PatchOperation
                    {
                        FileName = name, Action = PatchOperation.PatchAction.Add,
                        FinalHash = SHA256.HashData("patch output"u8)
                    },
                    new PatchOperation
                    {
                        FileName = "missing.bin", Action = PatchOperation.PatchAction.Add,
                        FinalHash = SHA256.HashData("missing"u8)
                    }
                ]
            });
        }
        var plan = new InstallPlan();
        plan.ApplyPatchFile(path);
        if (retry)
        {
            _onOpen = () => throw new IOException("Temporarily unavailable.");
            var blocked = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));
            Assert.That(blocked!.RolledBack, Is.False);
            Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("patch output"));
            _onOpen = null;
            var uninstall = new InstallPlan();
            uninstall.Uninstall();
            await Apply(uninstall);
            Assert.That(_fs.File.Exists(At(name)), Is.False);
            string saved = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
            Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(saved, name)), Is.EqualTo("original"));
            return;
        }
        _onRevert = () =>
        {
            Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo("patch output"));
            if (edited)
                Put(name, "newer player edit");
        };

        var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));

        Assert.That(failure!.RolledBack, Is.True);
        Assert.That(_reverts, Is.EqualTo(1));
        Assert.That(_fs.File.ReadAllText(At(name)), Is.EqualTo(edited ? "newer player edit" : "original"));
        Assert.That(_fs.File.Exists(At("missing.bin")), Is.False);
        string copy = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(copy, name)), Is.EqualTo("original"));
        Assert.That(_messages.Last(), Does.Contain(copy));
    }

    [TestCase(true, "KSP2_x64_Data/boot.config")]
    [TestCase(false, "KSP2_x64_Data/boot.config")]
    [TestCase(false, "Redux/Config/settings.cfg")]
    [TestCase(false, "Redux/config.json")]
    [Platform("Win")]
    public async Task LateFileLockLeavesARecoverableInstallAfterRollbackFails(bool keepConfig, string locked)
    {
        const string path = "KSP2_x64_Data/boot.config";
        if (locked != path)
        {
            var patch = new InstallPlan();
            patch.ApplyPatchFile(PatchFile(locked, "patch default"));
            await Apply(patch);
            Put(locked, "player settings");
        }
        Put(path, "live boot");
        Put("Redux/Config/settings.cfg", "player settings");
        Put("notes.txt", "personal");
        if (locked == path)
        {
            using var stream = _fs.File.Open(_archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Update);
            using var boot = zip.CreateEntry(path).Open();
            boot.Write("live boot"u8);
        }

        var plan = new InstallPlan();
        plan.Uninstall(keepConfig: keepConfig);
        Stream? held = null;
        _onOpen = () => held ??= _fs.File.Open(At(locked), FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var failure = await Assert.ThrowsAsync<InstallFailedException>(() => Apply(plan));
            Assert.That(failure!.RolledBack, Is.False);
        }
        finally
        {
            held?.Dispose();
            _onOpen = null;
        }
        Assert.That(_fs.File.Exists(_archive), Is.True);
        Assert.That(CacheService.InterruptedRestoreRoot(_fs, _entry.ExePath), Is.EqualTo(_root));
        var retry = new InstallPlan();
        retry.Uninstall(keepConfig: true, interruptedInstallationId: _entry.Id);
        await Apply(retry);

        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
        Assert.That(_fs.File.ReadAllText(At(locked)), Is.EqualTo(locked == path ? "live boot" : "player settings"));
        if (keepConfig)
            Assert.That(_fs.File.ReadAllText(At("Redux/Config/settings.cfg")), Is.EqualTo("player settings"));
        Assert.That(_fs.File.ReadAllText(At("notes.txt")), Is.EqualTo("personal"));
        Assert.That(_fs.Directory.Exists(At("UninstallTemp")), Is.False);
        Assert.That(_fs.File.Exists(_archive), Is.False);
    }

    [TestCase(true, "UninstallTemp/Missing/notes.txt")]
    [TestCase(false, "UninstallTemp/notes.txt")]
    public async Task InterruptedRestorePreservesFilesAddedBesideConfigDuringBundleReversion(bool parked, string note)
    {
        _fs.File.Delete(_entry.ExePath);
        if (parked)
            Put("UninstallTemp/Redux/Config/player.cfg", "settings");
        else
            _fs.Directory.CreateDirectory(At("UninstallTemp/Missing/Redux/Config"));
        _fs.Directory.CreateDirectory(At("UninstallTemp/Missing/Redux/BundleConversion"));
        _onRevert = () => Put(note, "keep this");
        var retry = new InstallPlan();
        retry.Uninstall(interruptedInstallationId: _entry.Id);
        await Apply(retry);

        var saved = _fs.Directory.GetDirectories(_parent, "Redux-preserved-*").Single();
        Assert.That(_fs.File.ReadAllText(_fs.Path.Combine(saved, note)), Is.EqualTo("keep this"));
        Assert.That(_messages, Has.Some.Contains(saved));
        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
        if (parked)
            Assert.That(_fs.File.ReadAllText(At("Redux/Config/player.cfg")), Is.EqualTo("settings"));
    }

    [Test]
    public async Task InterruptedRestoreNeverSweepsUpANewFileBesideItsMarker()
    {
        const string note = "UninstallTemp/Missing/notes-from-player.txt";
        _fs.File.Delete(_entry.ExePath);
        _fs.Directory.CreateDirectory(At("UninstallTemp/Missing/KSP2_x64.exe"));
        var retry = new InstallPlan();
        retry.Uninstall(interruptedInstallationId: _entry.Id);
        _onRevert = () =>
        {
            _onRevert = null;
            Put(note, "keep this");
        };
        await Assert.CatchAsync(() => Apply(retry));
        Assert.That(_fs.File.ReadAllText(At(note)), Is.EqualTo("keep this"));
        Assert.That(_fs.File.Exists(_archive), Is.True);

        _fs.File.Move(At(note), At("notes.txt"));
        Assert.That(CacheService.InterruptedRestoreRoot(_fs, _entry.ExePath), Is.EqualTo(_root));
        await Apply(retry);
        Assert.That(_fs.File.ReadAllText(_entry.ExePath), Is.EqualTo("original game"));
        Assert.That(_fs.File.ReadAllText(At("notes.txt")), Is.EqualTo("keep this"));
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
