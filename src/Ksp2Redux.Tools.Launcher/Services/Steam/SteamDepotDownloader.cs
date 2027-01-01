using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.Net;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using SteamKit2;
using SteamKit2.CDN;

namespace Ksp2Redux.Tools.Launcher.Services.Steam;

/// <summary>
/// One Steam depot to download, as listed in the app's product info.
/// </summary>
public sealed record SteamDepot(uint DepotId, ulong ManifestId, ulong Size);

/// <summary>
/// Progress through a game download.
/// </summary>
public sealed record SteamDownloadProgress(long DownloadedBytes, long TotalBytes, int FilesDone, int FilesTotal, string Stage);

public interface ISteamDepotDownloader
{
    /// <summary>
    /// Download publisher-pinned manifests for Windows depots belonging to the owned app.
    /// </summary>
    /// <param name="appId">The owned Steam app identity.</param>
    /// <param name="depots">The independently pinned depot and manifest selectors.</param>
    /// <param name="targetDirectory">The separate cache directory, never a managed installation.</param>
    /// <param name="progress">The download progress sink.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The task completing after the selected depot download.</returns>
    Task DownloadDepotsAsync(uint appId, IReadOnlyList<SteamDepot> depots, string targetDirectory,
        IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Pinned Steam depot preparation is not supported by this downloader.");
    /// <summary>
    /// Lists the Windows depots that make up the game, checking the signed-in account owns it.
    /// </summary>
    /// <exception cref="SteamSignInException">Not signed in, or the account does not own the game.</exception>
    Task<IReadOnlyList<SteamDepot>> GetDepotsAsync(uint appId, CancellationToken cancellationToken);

    /// <summary>
    /// Downloads the Windows build of the game into <paramref name="targetDirectory"/>. Files already
    /// there and matching Steam's checksums are kept, so an interrupted download picks up where it stopped.
    /// </summary>
    Task DownloadAsync(uint appId, string targetDirectory, IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken);

    /// <summary>
    /// Puts Steam's copy of some of the game's files back in <paramref name="targetDirectory"/>. Each file is
    /// downloaded beside the original, checked against Steam's checksum, then moved over it, so an interrupted
    /// restore leaves the original in place.
    /// </summary>
    /// <param name="appId">The owned Steam app identity.</param>
    /// <param name="targetDirectory">The legacy installation directory.</param>
    /// <param name="relativePaths">The files, relative to the game folder, with either kind of slash.</param>
    /// <param name="progress">The download progress sink.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The task completing after every selected file is restored.</returns>
    /// <exception cref="SteamSignInException">Not signed in, or the account does not own the game.</exception>
    /// <exception cref="InvalidDataException">Steam's file list does not have one of the files.</exception>
    /// <exception cref="IOException">A file could not be downloaded or did not match Steam's checksum.</exception>
    Task RestoreFilesAsync(uint appId, string targetDirectory, IReadOnlyCollection<string> relativePaths,
        IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken);
}

/// <summary>
/// Downloads a game's Windows depots straight from Steam's content servers.
/// </summary>
public class SteamDepotDownloader(ISteamSessionService session, IFileSystem fileSystem, ILogService log,
    IInstallationStateService installationStateService) : ISteamDepotDownloader
{
    public const uint KSP2_APP_ID = 954850;
    public const string GAME_FOLDER_NAME = "Kerbal Space Program 2";

    // Stage names the download window shows. It words them in the current language.
    public const string STAGE_CHECKING = "Checking your Steam library";
    public const string STAGE_READING = "Reading the file list";

    private static ILocalizationService Loc => LocalizationService.Default;

    /// <summary>
    /// Works out the folder a download into <paramref name="chosen"/> goes to.
    /// </summary>
    /// <returns>
    /// <paramref name="chosen"/> itself when it is already a "Kerbal Space Program 2" folder, otherwise a
    /// "Kerbal Space Program 2" folder inside it.
    /// </returns>
    public static string GameFolderIn(IFileSystem fileSystem, string chosen)
    {
        var trimmed = chosen.TrimEnd(fileSystem.Path.DirectorySeparatorChar, fileSystem.Path.AltDirectorySeparatorChar);
        return string.Equals(fileSystem.Path.GetFileName(trimmed), GAME_FOLDER_NAME, StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : fileSystem.Path.Combine(trimmed, GAME_FOLDER_NAME);
    }
    private const string BRANCH = "public";
    private const string RESTORE_SUFFIX = ".steam-restore";
    private const int MAX_CONCURRENT_CHUNKS = 8;
    private const int MAX_CHUNK_ATTEMPTS = 5;

    public async Task<IReadOnlyList<SteamDepot>> GetDepotsAsync(uint appId, CancellationToken cancellationToken)
    {
        var connection = RequireConnection();
        var tokens = await connection.Apps.PICSGetAccessTokens(appId, null);
        var request = new SteamApps.PICSRequest(appId);
        if (tokens.AppTokens.TryGetValue(appId, out var token)) request.AccessToken = token;

        var productInfo = await connection.Apps.PICSGetProductInfo(request, null);
        var app = productInfo.Results?
            .SelectMany(result => result.Apps)
            .Where(pair => pair.Key == appId)
            .Select(pair => pair.Value)
            .FirstOrDefault()
            ?? throw new SteamSignInException(Loc.Message("Steam.Depot.NoInfo"));

        var depots = SelectWindowsDepots(app.KeyValues["depots"], BRANCH);
        if (depots.Count == 0)
        {
            throw new SteamSignInException(Loc.Message("Steam.Depot.NoContent"));
        }

        // Steam only issues depot keys to owners, so this doubles as the ownership check.
        foreach (var depot in depots)
        {
            var key = await connection.Apps.GetDepotDecryptionKey(depot.DepotId, appId);
            if (key.Result != EResult.OK)
            {
                throw new SteamSignInException(Loc.Message("Steam.Depot.NotOwned"), key.Result);
            }
        }

        return depots;
    }

    /// <inheritdoc />
    public async Task DownloadAsync(uint appId, string targetDirectory, IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken)
    {
        if (appId == KSP2_APP_ID && await installationStateService.TryRedownloadClearedGameAsync(targetDirectory,
                stock => DownloadCoreAsync(appId, null, targetDirectory, null, progress, cancellationToken, stock, requireEmpty: true),
                cancellationToken))
            return;
        await DownloadCoreAsync(appId, null, targetDirectory, null, progress, cancellationToken);
    }

    /// <inheritdoc />
    public Task DownloadDepotsAsync(uint appId, IReadOnlyList<SteamDepot> depots, string targetDirectory,
        IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken)
    {
        if (depots.Count is < 1 or > 16 || depots.Any(depot => depot.DepotId == 0 || depot.ManifestId == 0) ||
            depots.Select(depot => depot.DepotId).Distinct().Count() != depots.Count)
            throw new InvalidDataException("Pinned Steam depot selectors are invalid.");
        return DownloadCoreAsync(appId, depots, targetDirectory, null, progress, cancellationToken);
    }

    /// <inheritdoc />
    public Task RestoreFilesAsync(uint appId, string targetDirectory, IReadOnlyCollection<string> relativePaths,
        IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken)
    {
        HashSet<string> wanted = [with(StringComparer.OrdinalIgnoreCase), .. relativePaths.Select(NormalizeDepotPath)];
        return wanted.Count == 0
            ? Task.CompletedTask
            : DownloadCoreAsync(appId, null, targetDirectory, wanted, progress, cancellationToken);
    }

    // Selective restores use checked temporary files. Pinned depots retain the owned Windows depot check.
    private async Task DownloadCoreAsync(uint appId, IReadOnlyList<SteamDepot>? pinnedDepots, string targetDirectory, HashSet<string>? only,
        IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken, StockBaselineManifest? replacement = null,
        bool requireEmpty = false)
    {
        if (replacement is null)
            installationStateService.EnsureLegacyMutationAllowed(targetDirectory);
        var connection = RequireConnection();
        progress.Report(new SteamDownloadProgress(0, 0, 0, 0, STAGE_CHECKING));
        var availableDepots = await GetDepotsAsync(appId, cancellationToken);
        if (pinnedDepots is not null && pinnedDepots.Any(depot => !availableDepots.Any(available => available.DepotId == depot.DepotId)))
            throw new InvalidDataException("The publisher selected a depot outside the owned app's Windows depot set.");
        var depots = pinnedDepots ?? availableDepots;

        var servers = await GetContentServersAsync(connection, appId);
        using var cdn = new Client(connection.Client);
        var authTokens = new ConcurrentDictionary<(uint Depot, string Host), string?>();

        var work = new List<(SteamDepot Depot, byte[] Key, DepotManifest Manifest)>();
        foreach (var depot in depots)
        {
            progress.Report(new SteamDownloadProgress(0, 0, 0, 0, STAGE_READING));
            var key = (await connection.Apps.GetDepotDecryptionKey(depot.DepotId, appId)).DepotKey;
            var requestCode = await connection.Content.GetManifestRequestCode(depot.DepotId, appId, depot.ManifestId, BRANCH);
            var manifest = await WithServerRetry(servers, depot, appId, connection, authTokens, cancellationToken,
                (server, token) => cdn.DownloadManifestAsync(depot.DepotId, depot.ManifestId, requestCode, server, key, null, token));
            if (manifest.FilenamesEncrypted) manifest.DecryptFilenames(key);
            work.Add((depot, key, manifest));
        }

        var files = work
            .SelectMany(item => (item.Manifest.Files ?? []).Select(file => (item.Depot, item.Key, File: file)))
            .Where(item => only is null || (!IsDirectory(item.File) && only.Contains(NormalizeDepotPath(item.File.FileName))))
            .ToList();
        if (only is not null)
        {
            var missing = only.Except(files.Select(item => NormalizeDepotPath(item.File.FileName)), StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0)
            {
                throw Loc.Message("Steam.Depot.MissingFiles", string.Join(", ", missing))
                    .ToException(message => new InvalidDataException(message));
            }
        }
        long totalBytes = files.Where(f => !IsDirectory(f.File)).Sum(f => (long)f.File.TotalSize);
        long downloadedBytes = 0;
        var filesDone = 0;
        var filesTotal = files.Count(f => !IsDirectory(f.File));

        void Report(string stage) => progress.Report(new SteamDownloadProgress(
            Interlocked.Read(ref downloadedBytes), totalBytes, Volatile.Read(ref filesDone), filesTotal, stage));

        InstallTransactionEngine? paths = null;
        if (replacement is null)
            installationStateService.EnsureLegacyMutationAllowed(targetDirectory);
        if (requireEmpty)
        {
            paths = new InstallTransactionEngine(fileSystem);
            ValidateReplacement(paths, targetDirectory, replacement, files.Where(item => !IsDirectory(item.File))
                .Select(item => (item.File.FileName, item.File.TotalSize)));
        }
        fileSystem.Directory.CreateDirectory(targetDirectory);
        foreach (var (_, _, file) in files.Where(f => IsDirectory(f.File)))
        {
            string directory = ResolveInside(targetDirectory, file.FileName);
            paths?.ValidateControlledPath(directory);
            fileSystem.Directory.CreateDirectory(directory);
        }

        using var throttle = new SemaphoreSlim(MAX_CONCURRENT_CHUNKS);
        Report("Downloading");

        await Parallel.ForEachAsync(files.Where(f => !IsDirectory(f.File)),
            new ParallelOptions { MaxDegreeOfParallelism = MAX_CONCURRENT_CHUNKS, CancellationToken = cancellationToken },
            async (item, token) =>
            {
                var path = ResolveInside(targetDirectory, item.File.FileName);
                paths?.ValidateControlledPath(path);
                fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(path)!);

                if (!requireEmpty && await IsAlreadyComplete(path, item.File, token))
                {
                    Interlocked.Add(ref downloadedBytes, (long)item.File.TotalSize);
                    Interlocked.Increment(ref filesDone);
                    Report("Downloading");
                    return;
                }

                var destination = only is null ? path : path + RESTORE_SUFFIX;
                var mode = requireEmpty ? FileMode.CreateNew : FileMode.Create;
                await using (var stream = fileSystem.FileStream.New(destination, mode, FileAccess.Write, FileShare.None))
                {
                    stream.SetLength((long)item.File.TotalSize);
                    var writeLock = new SemaphoreSlim(1, 1);
                    await Task.WhenAll(item.File.Chunks.Select(async chunk =>
                    {
                        await throttle.WaitAsync(token);
                        var buffer = ArrayPool<byte>.Shared.Rent((int)chunk.UncompressedLength);
                        try
                        {
                            var written = await WithServerRetry(servers, item.Depot, appId, connection, authTokens, token,
                                (server, cdnToken) => cdn.DownloadDepotChunkAsync(item.Depot.DepotId, chunk, server, buffer, item.Key, null, cdnToken));

                            await writeLock.WaitAsync(token);
                            try
                            {
                                stream.Position = (long)chunk.Offset;
                                await stream.WriteAsync(buffer.AsMemory(0, written), token);
                            }
                            finally
                            {
                                writeLock.Release();
                            }

                            Interlocked.Add(ref downloadedBytes, written);
                            Report("Downloading");
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                            throttle.Release();
                        }
                    }));
                }

                if (only is not null)
                {
                    if (!await IsAlreadyComplete(destination, item.File, token))
                    {
                        fileSystem.File.Delete(destination);
                        throw Loc.Message("Steam.Depot.ChecksumMismatch", item.File.FileName)
                            .ToException(message => new IOException(message));
                    }

                    fileSystem.File.Move(destination, path, true);
                }

                Interlocked.Increment(ref filesDone);
                Report("Downloading");
            });

        Report("Finished");
        log.Info($"Downloaded app {appId} ({filesTotal} files, {totalBytes} bytes) into {targetDirectory}.");
    }

    // Check the store's layout before downloading chunks. The coordinator verifies every original hash afterward.
    internal void ValidateReplacement(InstallTransactionEngine paths, string root, StockBaselineManifest? stock,
        IEnumerable<(string Name, ulong Size)> files)
    {
        paths.ValidateControlledPath(root);
        if (fileSystem.Directory.Exists(root) && fileSystem.Directory.EnumerateFileSystemEntries(root).Any())
            throw Loc.Message("Install.StockSource.Empty").ToException(message => new IOException(message));
        if (stock is null)
            return;
        var available = files.Select(file => (file.Name.Replace('\\', '/'), file.Size)).ToHashSet();
        foreach (var file in stock.Files)
        {
            if (!available.Contains((file.Path, (ulong)file.Length)))
                throw Loc.Message("Steam.Depot.IncompatibleStock", file.Path).ToException(message => new InvalidDataException(message));
        }
    }

    // Depot file names use backslashes. Callers may name a file with either kind of slash.
    private static string NormalizeDepotPath(string path) => path.Replace('/', '\\').TrimStart('\\');

    /// <summary>
    /// Picks the depots a Windows install needs from an app's <c>depots</c> product-info section.
    /// </summary>
    internal static IReadOnlyList<SteamDepot> SelectWindowsDepots(KeyValue depotsSection, string branch)
    {
        var depots = new List<SteamDepot>();
        foreach (var depot in depotsSection.Children)
        {
            if (!uint.TryParse(depot.Name, out var depotId)) continue;
            if (depot["depotfromapp"] != KeyValue.Invalid || depot["dlcappid"] != KeyValue.Invalid) continue;

            var osList = depot["config"]["oslist"].Value;
            if (!string.IsNullOrWhiteSpace(osList) &&
                !osList.Split(',').Contains("windows", StringComparer.OrdinalIgnoreCase)) continue;

            var branchNode = depot["manifests"][branch];
            // Newer product info nests the manifest id under "gid", older entries store it directly.
            var gid = branchNode["gid"] != KeyValue.Invalid ? branchNode["gid"].Value : branchNode.Value;
            if (!ulong.TryParse(gid, out var manifestId)) continue;

            var sizeText = branchNode["size"] != KeyValue.Invalid ? branchNode["size"].Value : depot["maxsize"].Value;
            ulong.TryParse(sizeText, out var size);
            depots.Add(new SteamDepot(depotId, manifestId, size));
        }

        return depots;
    }

    /// <summary>
    /// Joins a depot file name onto the install folder, refusing names that would escape it.
    /// </summary>
    internal string ResolveInside(string root, string depotFileName)
    {
        var relative = depotFileName.Replace('\\', fileSystem.Path.DirectorySeparatorChar);
        var fullRoot = fileSystem.Path.GetFullPath(root);
        var full = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(fullRoot, relative));
        var rootWithSeparator = fullRoot.EndsWith(fileSystem.Path.DirectorySeparatorChar) ? fullRoot : fullRoot + fileSystem.Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.Ordinal) && full != fullRoot)
        {
            throw new InvalidDataException($"The depot contains a file outside the install folder: {depotFileName}");
        }

        return full;
    }

    private static bool IsDirectory(DepotManifest.FileData file) => file.Flags.HasFlag(EDepotFileFlag.Directory);

    private async Task<bool> IsAlreadyComplete(string path, DepotManifest.FileData file, CancellationToken cancellationToken)
    {
        if (!fileSystem.File.Exists(path) || fileSystem.FileInfo.New(path).Length != (long)file.TotalSize) return false;

        await using var stream = fileSystem.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA1.HashDataAsync(stream, cancellationToken);
        return hash.AsSpan().SequenceEqual(file.FileHash);
    }

    private SteamConnection RequireConnection() =>
        session.Connection ?? throw new SteamSignInException(Loc.Message("Steam.Depot.SignInFirst"));

    private async Task<IReadOnlyList<Server>> GetContentServersAsync(SteamConnection connection, uint appId)
    {
        var servers = (await connection.Content.GetServersForSteamPipe())
            .Where(server => server.AllowedAppIds.Length == 0 || server.AllowedAppIds.Contains(appId))
            .Where(server => server.Type is "SteamCache" or "CDN")
            .OrderBy(server => server.WeightedLoad)
            .ToList();

        return servers.Count > 0
            ? servers
            : throw new SteamSignInException(Loc.Message("Steam.Depot.NoServers"));
    }

    // A 403 means the server wants a CDN auth token for this depot.
    private async Task<T> WithServerRetry<T>(
        IReadOnlyList<Server> servers, SteamDepot depot, uint appId, SteamConnection connection,
        ConcurrentDictionary<(uint Depot, string Host), string?> authTokens, CancellationToken cancellationToken,
        Func<Server, string?, Task<T>> action)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < MAX_CHUNK_ATTEMPTS; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var server = servers[(Random.Shared.Next(servers.Count) + attempt) % servers.Count];
            authTokens.TryGetValue((depot.DepotId, server.Host!), out var cdnToken);

            try
            {
                return await action(server, cdnToken);
            }
            catch (SteamKitWebRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden && cdnToken is null)
            {
                var auth = await connection.Content.GetCDNAuthToken(appId, depot.DepotId, server.Host!);
                authTokens[(depot.DepotId, server.Host!)] = auth.Result == EResult.OK ? auth.Token : null;
                last = ex;
            }
            catch (Exception ex) when (ex is SteamKitWebRequestException or HttpRequestException or IOException or TaskCanceledException
                                           && !cancellationToken.IsCancellationRequested)
            {
                log.Debug($"Content server {server.Host} failed ({ex.Message}), trying another.");
                last = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw ContentServersFailed(last);
    }

    internal static IOException ContentServersFailed(Exception? last) =>
        Loc.Message("Steam.Depot.ServersFailed").ToException(message => new IOException(message, last)
        {
            Data = { [FullSourceInstallationService.RECOVERY_GUIDANCE] = true }
        });
}
