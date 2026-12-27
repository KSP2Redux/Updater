using Octokit;

namespace Ksp2Redux.Tools.Uploader;

internal static class GitHubReleaseAssets
{
    /// <summary>
    /// List a release's files and delete what an interrupted upload left behind.
    /// </summary>
    /// <param name="releases">The GitHub releases client.</param>
    /// <param name="owner">The repository's owner.</param>
    /// <param name="repo">The repository's name.</param>
    /// <param name="releaseId">The release.</param>
    /// <returns>The completely uploaded files.</returns>
    internal static async Task<List<ReleaseAsset>> ReadAsync(IReleasesClient releases, string owner, string repo, long releaseId)
    {
        var assets = (await releases.GetAllAssets(owner, repo, releaseId)).ToList();
        // A failed upload can leave an empty asset in this state, and GitHub then refuses another file with its name.
        foreach (var unfinished in assets.Where(asset => asset.State == "starter").ToList())
        {
            await releases.DeleteAsset(owner, repo, unfinished.Id);
            assets.Remove(unfinished);
            Console.WriteLine($"Deleted unfinished GitHub upload: {unfinished.Name}");
        }
        return assets;
    }
}
