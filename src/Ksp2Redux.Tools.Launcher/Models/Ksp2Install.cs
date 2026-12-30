using System.IO.Abstractions;
using System.Xml;
using System.Xml.Linq;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Mono.Cecil;

namespace Ksp2Redux.Tools.Launcher.Models;

public class Ksp2Install
{
    private readonly IFileSystem _fileSystem;
    private readonly IModuleDefinitionService _moduleDefinitionService;

    /// <summary>
    /// If the path pointed to represents a valid KSP2 installation or not.
    /// </summary>
    public bool IsValid { get; }

    /// <summary>A missing executable may still allow explicit restoration of an interrupted legacy install.</summary>
    public string? InterruptedLegacyRestoreRoot => IsValid || HasManagedCatalog
        ? null : CacheService.InterruptedRestoreRoot(_fileSystem, ExePath);

    /// <summary>
    /// The distribution of the current install
    /// </summary>
    public Distribution Distribution { get; }

    internal Distribution Storefront { get; }

    /// <summary>
    /// Game version deteced from reflection.
    /// </summary>
    public GameVersion? GameVersion { get; private set; }

    /// <summary>
    /// The folder is managed even when an interrupted uninstall has already restored stock.
    /// </summary>
    public bool HasManagedCatalog { get; }

    /// <summary>Gets the published Omni release, or null for stock and legacy installations.</summary>
    public FullSourceReleaseIdentity? ManagedRelease { get; }

    internal string DiagnosticType => this switch
    {
        { ManagedRelease: not null } => "Omni",
        { HasManagedCatalog: true } => "managed (release unavailable)",
        { IsValid: false } => "unknown",
        { Distribution: Distribution.Redux or Distribution.Prepatched } => "legacy",
        _ => "stock"
    };

    /// <summary>
    /// Compare a selected version and recipe contract with the published installation generation.
    /// </summary>
    /// <param name="version">The selected feed version.</param>
    /// <param name="plan">The selected plan, or null for an installed or legacy version.</param>
    /// <returns>True if the selected release is installed, false otherwise.</returns>
    public bool IsInstalledVersion(GameVersion version, InstallPlan? plan = null) =>
        plan?.IsFullSource == true
            ? plan.MatchesInstalledRelease(ManagedRelease)
            : ManagedRelease is null && (version.Equals(GameVersion) || CompareEarlyStableBuild(version) == 0);

    public bool IsDowngrade(GameVersion target) =>
        Distribution == Distribution.Redux &&
        (GameVersion?.IsNewerThan(target) == true || CompareEarlyStableBuild(target) > 0);

    // Stable 0.2.7.0 through 0.2.8.2 shipped with 0.2.3.0 in VersionID. Compare those
    // releases by build, leaving the embedded version intact for delta patch selection.
    private int? CompareEarlyStableBuild(GameVersion target)
    {
        if (HasManagedCatalog || Distribution != Distribution.Redux ||
            GameVersion is not { VersionNumber: { Major: 0, Minor: 2, Build: 3, Revision: 0 } } player ||
            target.Channel != ReleaseChannels.STABLE ||
            target.VersionNumber is not { Major: 0, Minor: 2, Build: 7 or 8, Revision: >= 0 and <= 2 } ||
            !uint.TryParse(player.BuildNumber, out uint installed) || !uint.TryParse(target.BuildNumber, out uint published))
            return null;

        return installed.CompareTo(published);
    }

    /// <summary>Keep the installed build on downgrades and when a public Omni feed falls back to legacy patches.</summary>
    /// <param name="version">The newest version visible on the selected channel.</param>
    /// <param name="plan">The full-source plan, or null for a legacy patch.</param>
    /// <returns>True if the player must select a specific version to leave the installed release.</returns>
    public bool RequiresExplicitSelection(GameVersion version, InstallPlan? plan)
    {
        return IsDowngrade(version) ||
            (ManagedRelease?.Channel is ReleaseChannels.SNAPSHOT or ReleaseChannels.STABLE &&
             version.Channel is ReleaseChannels.SNAPSHOT or ReleaseChannels.STABLE && plan?.IsFullSource != true);
    }

    public Exception? VersionDetectionException { get; private set; }

    public string InstallDir { get; }

    public string ExePath { get; }

    public const string KSP2_EXE_NAME = "KSP2_x64.exe";

    /// <summary>The native macOS app bundle that sits beside KSP2_x64.exe.</summary>
    public const string MAC_APP_NAME = "KSP2.app";
    private const string MacExecutableFolder = MAC_APP_NAME + "/Contents/MacOS/";
    private const string MacInfoPlist = MAC_APP_NAME + "/Contents/Info.plist";
    private const string MacData = MAC_APP_NAME + "/Contents/Resources/Data/";
    internal const string NativeMacExecutable = MacExecutableFolder + "Kerbal Space Program 2";
    internal const string MacBundleExecutable = MacExecutableFolder + "KSP2";

    /// <summary>
    /// Whether a release path names the executable of the native macOS app, which must be installed with execute permission.
    /// </summary>
    /// <param name="relativePath">A path relative to the install root, with forward slashes.</param>
    public static bool IsNativeMacExecutable(string relativePath) => relativePath is NativeMacExecutable or MacBundleExecutable;

    /// <summary>
    /// Find the executable of the native macOS app in this install.
    /// </summary>
    /// <returns>The Unity player, or null if the native layer is absent, incomplete or linked outside the install.</returns>
    public string? FindNativeMacExecutable()
    {
        if (!IsValid || !_fileSystem.Directory.Exists(_fileSystem.Path.Combine(InstallDir, MAC_APP_NAME)))
            return null;
        try
        {
            // The native player uses its own game code and catalog, but still loads the Windows
            // sound banks and shared bundles. A leftover app alone cannot run after a downgrade.
            string executable = _fileSystem.File.Exists(_fileSystem.Path.Combine(InstallDir, NativeMacExecutable))
                ? NativeMacExecutable : MacBundleExecutable;
            if (!HasNativePath(executable, directory: false) ||
                !HasNativePath(MacInfoPlist, directory: false) ||
                (executable == MacBundleExecutable && !DeclaresBundleExecutable()) ||
                !HasNativePath(MacData + "Managed/Ksp2Redux.dll", directory: false) ||
                !HasNativePath(MacData + "StreamingAssets/aa/catalog.json", directory: false) ||
                !HasNativePath(MacData + "StreamingAssets/aa/settings.json", directory: false) ||
                !HasNativePath("KSP2_x64_Data/StreamingAssets/Audio/GeneratedSoundBanks/Windows/Init.bnk", directory: false) ||
                !HasNativePath("Redux/Addressables/StandaloneOSX", directory: true) ||
                !HasNativePath("Redux/Addressables/StandaloneWindows64", directory: true))
                return null;

            var binary = _fileSystem.Path.GetFullPath(_fileSystem.Path.Combine(InstallDir, executable));
            if (StockArchive.ReadUnixPermissions(_fileSystem, binary) is int mode && (mode & (int)UnixFileMode.UserExecute) == 0)
                return null;
            return binary;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or XmlException)
        {
            return null;
        }
    }

    // Unity can name the player after the bundle instead of the project. Only honor that exact
    // alternate name from Info.plist. Never interpret an arbitrary plist value as a path.
    private bool DeclaresBundleExecutable()
    {
        var info = _fileSystem.FileInfo.New(_fileSystem.Path.Combine(InstallDir, MacInfoPlist));
        if (info.Length is <= 0 or > 1024 * 1024)
            return false;
        using var input = info.OpenRead();
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024,
        });
        var keys = XDocument.Load(reader).Element("plist")?.Element("dict")?.Elements("key")
            .Where(key => key.Value == "CFBundleExecutable").ToArray();
        return keys is [var key] && key.ElementsAfterSelf().FirstOrDefault() is { Name.LocalName: "string", Value: "KSP2" };
    }

    private bool HasNativePath(string relativePath, bool directory)
    {
        var path = InstallDir;
        var parts = relativePath.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            path = _fileSystem.Path.Combine(path, parts[i]);
            var attributes = _fileSystem.File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != (directory || i < parts.Length - 1))
                return false;
        }
        return true;
    }

    private static string GetManagedFolder(IFileSystem fileSystem, string installDir)
        => fileSystem.Path.Combine(installDir, "KSP2_x64_Data", "Managed");

    private const string MainAssemblyFileName = "Assembly-CSharp.dll";
    private const string ReduxAssemblyName = "Ksp2Redux";
    private const string VersionTypeName = "VersionID";

    // Only Redux builds declare it, so it tells Redux game code from stock without trusting the folder layout.
    private const string ReduxChannelField = "CHANNEL_NAME";

    // Exists in Steam based installations, but doesn't exist in portable version.
    private const string SteamworksText = "KSP2_x64_Data/Plugins/Steamworks.NET.txt";
    private const string EpicGamesMarker = ".egstore";
    internal const string PrepatchMarker = "prepatched.nodelete";

    // Revert-to-stock keeps these folders under Redux: the config, and the bundle conversion journal with its
    // converted copies. A Redux folder holding only them is a stock install.
    private static readonly HashSet<string> KeptReduxFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Config",
        "BundleConversion",
    };

    /// <summary>
    /// Inspect an installation, using a reconciled launcher release identity for managed full-source builds.
    /// </summary>
    /// <param name="fileSystem">The filesystem abstraction.</param>
    /// <param name="moduleDefinitionService">The legacy assembly metadata reader.</param>
    /// <param name="exePath">The configured game executable.</param>
    /// <param name="managedRelease">The reconciled catalog release identity, or null for legacy and stock installs.</param>
    /// <param name="hasManagedCatalog">Whether this folder still requires a managed stock handoff.</param>
    public Ksp2Install(IFileSystem fileSystem, IModuleDefinitionService moduleDefinitionService, string exePath,
        FullSourceReleaseIdentity? managedRelease = null, bool hasManagedCatalog = false)
    {
        _fileSystem = fileSystem;
        _moduleDefinitionService = moduleDefinitionService;
        ExePath = exePath;
        ManagedRelease = managedRelease;
        HasManagedCatalog = hasManagedCatalog || managedRelease is not null;

        IsValid = _fileSystem.File.Exists(exePath) && _fileSystem.Path.GetFileName(exePath) == KSP2_EXE_NAME;
        if (IsValid || managedRelease is not null)
        {
            InstallDir = _fileSystem.Path.GetDirectoryName(exePath)!;
            var isSteam = _fileSystem.Path.Exists(_fileSystem.Path.Combine(InstallDir, SteamworksText));
            var isEpic = _fileSystem.Path.Exists(_fileSystem.Path.Combine(InstallDir, EpicGamesMarker));
            var reduxDir = _fileSystem.Path.Combine(InstallDir, "Redux");
            var isRedux = _fileSystem.Directory.Exists(reduxDir)
                && _fileSystem.Directory.EnumerateFileSystemEntries(reduxDir)
                    .Any(p => !KeptReduxFolders.Contains(_fileSystem.Path.GetFileName(p)));
            var isPrepatch = _fileSystem.Path.Exists(_fileSystem.Path.Combine(InstallDir, PrepatchMarker));

            bool? gameCodeIsRedux = managedRelease is not null ? true : TryDetectGameVersionFromMainAssembly(InstallDir);
            if (managedRelease is not null)
            {
                string[] components = managedRelease.Version.Split('.');
                GameVersion = new GameVersion
                {
                    VersionNumber = Version.Parse(string.Join('.', components[..4])), BuildNumber = components[4],
                    Channel = managedRelease.Channel
                };
            }

            // Verifying the game files through the store puts the stock game code back but leaves everything Redux
            // added, so the Redux folder alone is not proof. When the game code was read, it decides.
            Storefront = isSteam ? Distribution.Steam : isEpic ? Distribution.Epic : Distribution.Portable;
            Distribution = gameCodeIsRedux ?? isRedux ? Distribution.Redux :
                isPrepatch ? Distribution.Prepatched : Storefront;
        }
        else
        {
            InstallDir = "";
        }
    }

    // Returns whether the game code is a Redux build, or null when no version could be read.
    private bool? TryDetectGameVersionFromMainAssembly(string installDir)
    {
        try
        {
            string managed = GetManagedFolder(_fileSystem, installDir);
            using var main = ReadMainAssembly(managed);
            if (main is not null)
            {
                var declared = main.Types.SingleOrDefault(t => t.FullName == VersionTypeName);
                var exported = main.ExportedTypes.SingleOrDefault(t => t.FullName == VersionTypeName);
                if (declared is not null && exported is null)
                {
                    bool isRedux = declared.Fields.Any(f => f.Name == ReduxChannelField);
                    GameVersion = GameVersion.FromVersionIDType(declared, isRedux);
                    return isRedux;
                }

                // Only the historical Redux facade can redirect the reader. Never use metadata as a file path.
                if (declared is not null || exported is not
                    { IsForwarder: true, Scope: AssemblyNameReference { Name: ReduxAssemblyName } })
                    throw new InvalidOperationException($"{MainAssemblyFileName} has no unambiguous {VersionTypeName} declaration or Redux forwarder.");
            }

            using var redux = _moduleDefinitionService.ReadModule(_fileSystem.Path.Combine(managed, ReduxAssemblyName + ".dll"));
            if (redux.Assembly?.Name.Name != ReduxAssemblyName || redux.ExportedTypes.Any(t => t.FullName == VersionTypeName))
                throw new InvalidOperationException($"Expected {ReduxAssemblyName}.dll to declare {VersionTypeName}.");
            GameVersion = GameVersion.FromVersionIDType(redux.Types.Single(t => t.FullName == VersionTypeName), true);
            return true;
        }
        catch (Exception e)
        {
            GameVersion = null;
            VersionDetectionException = e;
            return null;
        }
    }

    // Source players omit the facade. A damaged or inaccessible stock assembly must still take
    // precedence over any Redux files left behind by store verification.
    private ModuleDefinition? ReadMainAssembly(string managedFolder)
    {
        string path = _fileSystem.Path.Combine(managedFolder, MainAssemblyFileName);
        try
        {
            return _moduleDefinitionService.ReadModule(path);
        }
        catch (FileNotFoundException) when (!_fileSystem.Path.Exists(path))
        {
            return null;
        }
    }

    public override string ToString()
    {
        return
            $"Ksp2Install: IsValid:{IsValid} Distribution:{Distribution} GameVersion:{GameVersion} Dir:\"{InstallDir}\"";
    }
}
