using System.Collections.Concurrent;
using System.Net;
using System.Runtime.ExceptionServices;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    // Each descriptor is several megabytes, so read only a few at the same time.
    private const int MAX_DESCRIPTOR_READS = 4;

    // One published update between the installed build and the selected one.
    private sealed record UpdateStep(AuthorityRelease Release, FullSourceUpdateArtifact Update);

    // Where the packs of one update inside a combined recipe come from.
    internal sealed record CombinedUpdate(string Url, string Marker, string Sha256, string PackPrefix, int PackCount, bool HasMirror);

    // The apply step looks up the updates again against a fresh feed. A feed entry pins its descriptor by digest, so the
    // updates read for an entry stay correct for as long as the feed lists that entry.
    private readonly ConcurrentDictionary<FullSourceReleaseReference, IReadOnlyList<FullSourceUpdateArtifact>> _publishedUpdates = new();

    // Only a missing separate update can give way to the full release here. Keep transport, integrity
    // and cancellation failures on their normal paths, including the option to retry another mirror.
    private async Task<RecipeArtifact?> TryReadDirectUpdateAsync(AuthorityRelease release, FullSourceUpdateArtifact update,
        Action<long, long>? downloadProgress, Action<LogMessage>? reportPreparation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RecipeArtifact artifact;
        try
        {
            artifact = await InspectArtifactAsync(release, ArtifactUrl(update.R2ArtifactUrl, update.GitHubArtifactUrl),
                update.MarkerSize, update.MarkerSha256, update.AssetPrefix, 0, update.DownloadBytes, downloadProgress, ct);
        }
        catch (Exception failure) when (!ct.IsCancellationRequested && MissingUpdate(failure) is { } reason)
        {
            reportPreparation?.Invoke(Loc.Message(reason));
            return null;
        }
        ReleaseRecipePipeline.ValidateUpdateFeedArtifact(artifact.Manifest, release.Descriptor.TargetManifest, update);
        return artifact;
    }

    // A build only publishes an update from the build before it. Find the shortest chain of these updates from the
    // installed build to the selected one, oldest first. The list is empty when there is no such chain.
    private async Task<IReadOnlyList<UpdateStep>> FindSkippedUpdatesAsync(AuthorityRelease target, Func<string?, bool> isInstalled,
        CancellationToken ct, Action<LogMessage>? reportPreparation = null)
    {
        IReadOnlyList<UpdateStep> NoRoute(string reason)
        {
            ct.ThrowIfCancellationRequested();
            reportPreparation?.Invoke(Loc.Message(reason));
            return [];
        }

        // Without a listed installed build there is nothing to start from, so do not read any descriptor.
        if (target.Listed.FirstOrDefault(release => Publishes(release, isInstalled)) is not { } installed)
            return NoRoute("Install.Preparation.InstalledBuildNotListed");
        GameVersion oldest = installed.Patch.ParseVersion();
        GameVersion newest = target.Patch.ParseVersion();
        if (oldest.IsNewerThan(newest))
            return NoRoute("Install.Preparation.OlderBuild");
        var releases = target.Listed.Select(release => (Release: release, Version: release.Patch.ParseVersion()))
            .Where(build => build.Version.IsNewerThan(oldest) && newest.IsNewerThan(build.Version)).ToList();
        if (releases.Count == 0)
            return NoRoute("Install.Preparation.NoUpdatePath");
        releases.Sort((left, right) => left.Version.IsNewerThan(right.Version) ? 1 : right.Version.IsNewerThan(left.Version) ? -1 : 0);
        releases.Add((target, newest));

        var updates = new (IReadOnlyList<FullSourceUpdateArtifact> Artifacts, string? Failure)[releases.Count];
        // The apply-time authority recheck must not announce the same search or a second route.
        using (var builds = reportPreparation is null ? null : new FileWorkProgress(
            new InstallProgressMessage("Checking available updates", "Install.Progress.CheckingUpdates"), releases.Count,
            new InstallProgressMessage("builds", "Install.Progress.Units.Builds")))
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, releases.Count),
                new ParallelOptions { MaxDegreeOfParallelism = MAX_DESCRIPTOR_READS, CancellationToken = ct },
                async (index, token) =>
                {
                    using var item = builds?.BeginFile();
                    updates[index] = await ReadUpdatesAsync(releases[index].Release, token);
                    item?.Complete();
                });
        }

        // An update starts from an older build, so one pass from the oldest build reaches every build that has a chain.
        var chains = new List<(AuthorityRelease Release, List<UpdateStep> Steps)>();
        for (int index = 0; index < releases.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var release = releases[index].Release;
            List<UpdateStep>? shortest = null;
            foreach (var update in updates[index].Artifacts)
            {
                var before = isInstalled(update.SourceDigest) ? []
                    : chains.Where(chain => Publishes(chain.Release, digest => update.SourceDigest.Equals(digest, StringComparison.OrdinalIgnoreCase)))
                        .Select(chain => chain.Steps).MinBy(steps => steps.Count);
                if (before is not null && (shortest is null || before.Count + 1 < shortest.Count))
                    shortest = [.. before, new UpdateStep(release, update)];
            }
            if (shortest is not null)
                chains.Add((release, shortest));
        }
        return chains.FirstOrDefault(chain => ReferenceEquals(chain.Release, target)).Steps
            ?? NoRoute(updates.FirstOrDefault(item => item.Failure is not null).Failure ?? "Install.Preparation.NoUpdatePath");
    }

    // A build has two digests if its published file list still named boot.config. An update can name either one.
    private static bool Publishes(AuthorityRelease release, Func<string?, bool> matches) => release.Patch switch
    {
        { Omni: { } reference } => matches(reference.TargetManifestSha256) || matches(reference.NormalizedTargetManifestSha256),
        { FullSource: { } descriptor } => matches(descriptor.TargetManifestSha256) || matches(descriptor.GetNormalizedTargetManifestSha256()),
        _ => false
    };

    private async Task<(IReadOnlyList<FullSourceUpdateArtifact> Artifacts, string? Failure)> ReadUpdatesAsync(
        AuthorityRelease release, CancellationToken ct)
    {
        if (release.Patch.Omni is not { } reference)
            return (release.Descriptor.UpdateArtifacts ?? [], null);
        if (_publishedUpdates.TryGetValue(reference, out var known))
            return (known, null);
        try
        {
            var read = await ReadDescriptorAsync(release, ct);
            return (_publishedUpdates[reference] = read.Descriptor.UpdateArtifacts ?? [], null);
        }
        catch (Exception failure) when (!ct.IsCancellationRequested && CannotCombine(failure) is { } reason)
        {
            // A different chain may bypass this build. Report the gap only if the search fails.
            return ([], reason);
        }
    }

    // Downloads the updates of the skipped builds and combines them into one recipe that reads only the installed files.
    // Returns null when a published update is missing or cannot be combined, so the original files are used instead.
    private async Task<RecipeArtifact?> TryCombineUpdatesAsync(AuthorityRelease release, IReadOnlyList<UpdateStep> steps,
        Action<long, long>? downloadProgress, Action<LogMessage>? reportPreparation, CancellationToken ct)
    {
        reportPreparation?.Invoke(Loc.Message("Install.Preparation.CombiningUpdates", steps.Count));
        ct.ThrowIfCancellationRequested();
        var sources = steps.Select(step => ArtifactUrl(step.Update.R2ArtifactUrl, step.Update.GitHubArtifactUrl))
            .Select(source => source with { HasPublicMirrors = HasMirror(release, source.HasPublicMirrors) }).ToArray();
        var requests = steps.Zip(sources, (step, source) => Request(release.Feed, source.Url, step.Update.MarkerSize,
            step.Update.MarkerSha256, step.Release.Patch.Version, source.HasPublicMirrors)).ToArray();
        long declaredBytes = steps.Sum(step => step.Update.DownloadBytes);
        var downloads = Task.WhenAll(_downloads.EnqueueAll(requests, _configuration.Config.PatchDownloadSource,
            _configuration.Config.MaxConcurrentChunkDownloads, _ => { }, (bytes, _) => downloadProgress?.Invoke(bytes, declaredBytes), ct));
        string[] markers;
        try
        {
            markers = await downloads;
        }
        catch (Exception failure) when (!ct.IsCancellationRequested && MissingUpdate(failure) is { } reason)
        {
            // WhenAll throws only one failure. A missing file must not hide a concurrent transfer error.
            if (downloads.Exception?.InnerExceptions.FirstOrDefault(error => MissingUpdate(error) is null) is { } other)
                ExceptionDispatchInfo.Throw(other);
            reportPreparation?.Invoke(Loc.Message(reason));
            return null;
        }

        try
        {
            return await Task.Run(() =>
            {
                using var progress = new FileWorkProgress(
                    new InstallProgressMessage("Combining updates", "Install.Progress.CombiningUpdates"), steps.Count,
                    new InstallProgressMessage("updates", "Install.Progress.Units.Updates"));
                ReleaseRecipeManifest? combined = null;
                var updates = new CombinedUpdate[steps.Count];
                for (int index = steps.Count - 1; index >= 0; index--)
                {
                    ct.ThrowIfCancellationRequested();
                    using var item = progress.BeginFile();
                    var (published, update) = steps[index];
                    string target = published.Patch.Omni?.TargetManifestSha256 ?? published.Descriptor.TargetManifestSha256;
                    var manifest = _pipeline.InspectDownloaded(markers[index], update.MarkerSize, update.MarkerSha256, target, ct);
                    ReleaseRecipePipeline.ValidateUpdateFeedArtifact(manifest, manifest.TargetManifest, update);
                    updates[index] = new CombinedUpdate(sources[index].Url, markers[index], update.MarkerSha256, update.AssetPrefix,
                        manifest.Packs.Count, sources[index].HasPublicMirrors);
                    combined = combined is null ? manifest : ReleaseRecipePipeline.CombineUpdates(manifest, combined);
                    ct.ThrowIfCancellationRequested();
                    item.Complete();
                }
                var newest = updates[^1];
                return new RecipeArtifact(newest.Url, newest.Marker, newest.Sha256, newest.PackPrefix, combined!, newest.HasMirror)
                {
                    Updates = updates
                };
            }, ct);
        }
        catch (InvalidDataException) when (!ct.IsCancellationRequested)
        {
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.CannotCombineUpdates"));
            return null;
        }
    }

    private static string? CannotCombine(Exception failure) => failure is InvalidDataException
        ? "Install.Preparation.CannotCombineUpdates" : MissingUpdate(failure);

    private static string? MissingUpdate(Exception failure) => failure switch
    {
        PatchDownloadException { InnerException: HttpRequestException request } => MissingUpdate(request),
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "Install.Preparation.UpdateMissing",
        HttpRequestException { StatusCode: HttpStatusCode.Gone } => "Install.Preparation.UpdateExpired",
        _ => null
    };
}
