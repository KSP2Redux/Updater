using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Transactions;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Uploader;

internal sealed class FullSourceUpload
{
    private const int MAX_CONTROL_BYTES = 16 * 1024 * 1024;

    private readonly string _channel;

    internal FullSourceUpload(ReleasePatch patch, string channel, List<Asset> assets, string r2Prefix, string githubPrefix)
    {
        Patch = patch;
        _channel = channel;
        Assets = assets;
        R2Prefix = r2Prefix;
        GitHubPrefix = githubPrefix;
    }

    internal ReleasePatch Patch { get; }
    internal IReadOnlyList<Asset> Assets { get; }
    internal string R2Prefix { get; }
    internal string GitHubPrefix { get; }

    /// <summary>
    /// Check a prepared publication and write the descriptor for its destination, leaving the publication unchanged.
    /// </summary>
    /// <param name="upload">The upload settings.</param>
    /// <param name="manifestPath">The settings file, which relative paths start from.</param>
    /// <param name="owner">The destination repository's owner.</param>
    /// <param name="repo">The destination repository's name.</param>
    /// <param name="tag">The destination release's tag.</param>
    /// <param name="workingDirectory">This run's own directory for the descriptor file.</param>
    /// <returns>The feed entry and the files to upload.</returns>
    /// <exception cref="InvalidDataException">Thrown when the publication does not match the upload.</exception>
    internal static FullSourceUpload Read(UploadManifest upload, string manifestPath, string owner, string repo, string tag,
        string workingDirectory)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(upload.FullSourcePublication!, directory));
        string artifact = Path.Combine(root, "artifact");
        string feedPath = Path.Combine(root, "release-manifest.json");
        string resultPath = Path.Combine(root, "publication-result.json");
        var fs = new RealFileSystem();
        var paths = new InstallTransactionEngine(fs);
        paths.ValidateControlledPath(feedPath);
        paths.ValidateControlledPath(resultPath);
        ReleaseManifest feed = ReadDocument<ReleaseManifest>(feedPath);
        ReleaseManifestValidator.ValidateHosted(feed);
        if (feed.SchemaVersion != 3 || feed.Channel != upload.Channel || feed.Patches.Count != 1 ||
            feed.Patches[0].Version != upload.Version || feed.Patches[0].FullSource is not { } descriptor)
            throw new InvalidDataException("Prepared full-source publication differs from the upload version or channel.");

        ReleasePatch patch = feed.Patches[0];
        ReleaseRecipePublication publication = ReadDocument<PublicationResult>(resultPath).Publication;
        if (!string.Equals(publication.ArtifactSha256, patch.ChecksumSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(publication.TargetManifestSha256, descriptor.TargetManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Prepared feed and publication receipt identify different artifacts.");

        var pipeline = new ReleaseRecipePipeline(fs);
        ReleaseRecipeManifest recipe = pipeline.Inspect(artifact, patch.ChecksumSha256, descriptor.TargetManifestSha256);
        if (!feed.Channel.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ||
            !patch.Version.All(character => char.IsAsciiDigit(character) || character == '.'))
            throw new InvalidDataException("Invalid release channel or version for hosted publication.");
        string r2Prefix = $"full-source/{feed.Channel}/{patch.Version}/{patch.ChecksumSha256.ToLowerInvariant()}/";
        string githubPrefix = $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/download/{Uri.EscapeDataString(tag)}/";
        string r2Url = upload.Channel is "stable" or "beta"
            ? $"{upload.R2PublicBaseUrl.TrimEnd('/')}/{r2Prefix}" : githubPrefix;
        ReleasePatch hosted = patch with
        {
            Label = upload.Label ?? patch.Label,
            FullSource = descriptor with
            {
                R2ArtifactUrl = $"{r2Url}release.json",
                GitHubArtifactUrl = $"{githubPrefix}release.json",
                UpdateArtifacts = descriptor.UpdateArtifacts?.Select(update => update with
                {
                    R2ArtifactUrl = $"{r2Url}{update.AssetPrefix}release.json",
                    GitHubArtifactUrl = $"{githubPrefix}{update.AssetPrefix}release.json",
                }).ToList(),
            },
        };
        ReleaseManifestValidator.ValidatePatch(hosted);
        long packBytes = recipe.Packs.Sum(pack => (long)pack.Length);
        if (publication.StoredPackBytes != packBytes)
            throw new InvalidDataException("Prepared publication pack bytes differ from the artifact.");
        ReleaseRecipePipeline.ValidateFeedArtifact(recipe, descriptor, patch.Size);

        var assets = new List<Asset>(recipe.Packs.Count + 1);
        AddArtifactAssets(assets, artifact, recipe, patch.Size, patch.ChecksumSha256, "");
        foreach (var update in descriptor.UpdateArtifacts ?? [])
        {
            string updateRoot = Path.Combine(root, "updates", update.SourceDigest.ToLowerInvariant(), "artifact");
            var updateRecipe = pipeline.Inspect(updateRoot, update.MarkerSha256, descriptor.TargetManifestSha256);
            ReleaseRecipePipeline.ValidateUpdateFeedArtifact(updateRecipe, descriptor.TargetManifest, update);
            ReleaseManifestValidator.ValidateHostedGameContract(ReleaseRecipePipeline.GetSourceContract(updateRecipe, update.SourceDigest));
            AddArtifactAssets(assets, updateRoot, updateRecipe, update.MarkerSize, update.MarkerSha256, update.AssetPrefix);
        }
        if (assets.Count > ReleaseRecipePipeline.MAX_HOSTED_PACKS)
            throw new InvalidDataException("The combined stock and update assets exceed the hosted release asset count.");
        foreach (var asset in assets)
        {
            paths.ValidateControlledPath(asset.Path);
            if (new FileInfo(asset.Path).Length != asset.Size)
                throw new InvalidDataException($"The local release asset {asset.Name} has the wrong length.");
        }
        // The descriptor names the final artifact URLs, so it can only be written for this destination.
        var (entry, descriptorJson) = FullSourceReleaseReference.Create(hosted,
            r2Url + FullSourceReleaseReference.DESCRIPTOR_NAME, githubPrefix + FullSourceReleaseReference.DESCRIPTOR_NAME);
        assets.Add(WriteDescriptor(workingDirectory, entry, descriptorJson));
        return new FullSourceUpload(entry, feed.Channel, assets, r2Prefix, githubPrefix);
    }

    private static Asset WriteDescriptor(string directory, ReleasePatch entry, byte[] json)
    {
        string path = Path.Combine(directory, FullSourceReleaseReference.DESCRIPTOR_NAME);
        File.WriteAllBytes(path, json);
        return new Asset(FullSourceReleaseReference.DESCRIPTOR_NAME, path, json.Length, entry.Omni!.DescriptorSha256);
    }

    /// <summary>
    /// Move the inline descriptor of a release published before hosted descriptors into a file for its own GitHub release.
    /// </summary>
    /// <param name="patch">The entry with the inline descriptor.</param>
    /// <param name="owner">The feed repository's owner.</param>
    /// <param name="repo">The feed repository's name.</param>
    /// <param name="directory">An empty directory for the descriptor file.</param>
    /// <returns>The small feed entry, the file to upload, its release's tag and the release's download prefix.</returns>
    /// <exception cref="InvalidDataException">Thrown when the entry's artifact is not in the feed repository's releases.</exception>
    internal static (ReleasePatch Entry, Asset Asset, string Tag, string GitHubPrefix) HostInlineDescriptor(
        ReleasePatch patch, string owner, string repo, string directory)
    {
        string url = patch.FullSource!.GitHubArtifactUrl;
        string prefix = url[..(url.LastIndexOf('/') + 1)];
        string releases = $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/download/";
        if (!prefix.StartsWith(releases, StringComparison.OrdinalIgnoreCase) || prefix[releases.Length..].Split('/') is not [{ Length: > 0 } tag, ""])
            throw new InvalidDataException($"Release {patch.Version} is not hosted in the feed repository, so its descriptor cannot be added there.");
        string hosted = prefix + FullSourceReleaseReference.DESCRIPTOR_NAME;
        var (entry, json) = FullSourceReleaseReference.Create(patch, hosted, hosted);
        return (entry, WriteDescriptor(directory, entry, json), Uri.UnescapeDataString(tag), prefix);
    }

    private static void AddArtifactAssets(List<Asset> assets, string root, ReleaseRecipeManifest recipe,
        long markerSize, string markerHash, string prefix)
    {
        if (recipe.PackProfile != ReleaseRecipePipeline.HOSTED_PACK_PROFILE)
            throw new InvalidDataException("Prepare the publication with the hosted pack profile before uploading.");
        int start = assets.Count;
        for (int index = 0; index < recipe.Packs.Count; index++)
        {
            var pack = recipe.Packs[index];
            string name = $"pack-{index:D6}.bin";
            assets.Add(new Asset(prefix + name, Path.Combine(root, name), pack.Length, pack.Sha256));
        }
        // Publish the immutable recipe after its packs and update the mutable feeds last.
        assets.Add(new Asset(prefix + "release.json", Path.Combine(root, "release.json"), markerSize, markerHash));
        if (!Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal)
            .SetEquals(assets.Skip(start).Select(asset => Path.GetFileName(asset.Path))))
            throw new InvalidDataException("Publication directory does not contain exactly the declared release assets.");
    }

    /// <summary>
    /// Add this release to its channel's feed and apply the channel's retention.
    /// </summary>
    /// <param name="feed">The current feed, which this changes.</param>
    /// <param name="retainBetaReleases">The number of beta versions to keep, whatever their format.</param>
    /// <returns>The entries removed from the feed.</returns>
    /// <exception cref="InvalidDataException">Thrown when the feed cannot take this release.</exception>
    internal List<ReleasePatch> AddTo(ReleaseManifest feed, int retainBetaReleases)
    {
        bool isPublic = feed.Channel is "stable" or "beta";
        if (feed.Channel != _channel)
            throw new InvalidDataException("Destination feed has a different channel.");
        // Both mirrors get this document, and a launcher that downloads from R2 refuses a whole-file GitHub patch.
        if (isPublic && feed.Patches.Any(patch => patch.Url is not null))
            throw new InvalidDataException("Migrate the feed's whole-file patches to R2 parts before publishing an Omni release to it.");
        ReleasePatch[] conflicts = feed.Patches.Where(existing =>
            existing.ReleaseId == Patch.ReleaseId || existing.Version == Patch.Version).ToArray();
        if (conflicts.Length == 0)
            feed.Patches.Insert(0, Patch);
        else if (conflicts.Length != 1 || !IsSamePublication(conflicts[0]))
            throw new InvalidDataException("The destination already uses this version or release ID for a different artifact.");
        else if (conflicts[0].FullSource is not null)
        {
            // The incoming assets already include this descriptor. Keep the original time and position.
            feed.Patches[feed.Patches.IndexOf(conflicts[0])] = Patch with { ReleasedAt = conflicts[0].ReleasedAt };
        }
        List<ReleasePatch> removed = [];
        if (!isPublic && !string.IsNullOrWhiteSpace(Patch.Label))
        {
            removed = feed.Patches.Where(existing => existing.Label == Patch.Label && existing.Version != Patch.Version).ToList();
            feed.Patches = feed.Patches.Except(removed).ToList();
        }
        if (feed.Channel == "beta")
        {
            removed = RetainBetaVersions(feed, retainBetaReleases);
            if (feed.Patches.All(patch => patch.ReleaseId != Patch.ReleaseId))
                throw new InvalidDataException("The full-source release falls outside the beta retention window.");
        }
        return removed;
    }

    private bool IsSamePublication(ReleasePatch existing)
    {
        // A schema-three entry still has its descriptor inline. Compare the exact bytes and
        // both destinations it would have had if it were prepared by the current uploader.
        if (existing.FullSource is { } inline && Patch.Omni is not null)
            existing = FullSourceReleaseReference.Create(existing,
                DescriptorUrl(inline.R2ArtifactUrl), DescriptorUrl(inline.GitHubArtifactUrl)).Entry;
        return existing with { ReleasedAt = Patch.ReleasedAt } == Patch;

        static string DescriptorUrl(string marker)
        {
            const string suffix = "/release.json";
            if (!marker.EndsWith(suffix, StringComparison.Ordinal))
                throw new InvalidDataException("The published artifact has an unexpected marker URL.");
            return marker[..^suffix.Length] + "/" + FullSourceReleaseReference.DESCRIPTOR_NAME;
        }
    }

    internal static List<ReleasePatch> RetainBetaVersions(ReleaseManifest feed, int retainBetaReleases)
    {
        var retainedVersions = feed.Patches
            .GroupBy(patch => patch.Version, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Max(patch => patch.ReleasedAt))
            .Take(Math.Max(1, retainBetaReleases))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = feed.Patches.Where(patch => !retainedVersions.Contains(patch.Version)).ToList();
        feed.Patches = feed.Patches.Where(patch => retainedVersions.Contains(patch.Version)).ToList();
        return removed;
    }

    private static T ReadDocument<T>(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MAX_CONTROL_BYTES)
            throw new InvalidDataException("Local publication control exceeds its byte budget.");
        return JsonSerializer.Deserialize<T>(stream, new JsonSerializerOptions { AllowDuplicateProperties = false })
            ?? throw new InvalidDataException("A local publication control is empty.");
    }

    internal sealed record Asset(string Name, string Path, long Size, string Sha256)
    {
        internal FileStream OpenVerified()
        {
            var stream = File.OpenRead(Path);
            try
            {
                if (stream.Length != Size || !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), Sha256,
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The local release asset {Name} differs from its declared SHA-256.");
                stream.Position = 0;
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
    }

    private sealed record PublicationResult(ReleaseRecipePublication Publication);
}

internal sealed class FullSourceAssetIdentity
{
    public string? Digest { get; set; }
}
