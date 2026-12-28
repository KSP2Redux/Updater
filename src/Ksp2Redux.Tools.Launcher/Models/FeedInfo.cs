using System.Text.Json.Serialization;
using Ksp2Redux.Tools.Common.Models;

namespace Ksp2Redux.Tools.Launcher.Models;

public class FeedInfo
{
    public string Repository { get; set; } = string.Empty;
    public string? Token { get; set; }

    /// <summary>
    /// Gets or sets an environment-variable reference used instead of saving a token in the configuration.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TokenEnvironmentVariable { get; set; }
    public string Filename { get; set; } = string.Empty;
    public string? R2ManifestUrl { get; set; }
    public string? GitHubManifestUrl { get; set; }

    // Only the default public feeds have a companion recipe list. Older profiles may lack mirror URLs.
    internal string? PublicChannel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Repository)) return null;
            string repository = Repository.TrimEnd('/');
            if ((!repository.Equals(LauncherConfig.PUBLIC_REPOSITORY, StringComparison.OrdinalIgnoreCase) &&
                 !repository.Equals("KSP2Redux/Redux", StringComparison.OrdinalIgnoreCase)) ||
                !string.IsNullOrWhiteSpace(Token) || !string.IsNullOrWhiteSpace(TokenEnvironmentVariable) ||
                (!string.IsNullOrWhiteSpace(R2ManifestUrl) && R2ManifestUrl != $"{LauncherConfig.R2_MANIFEST_BASE_URL}/{Filename}") ||
                (!string.IsNullOrWhiteSpace(GitHubManifestUrl) && GitHubManifestUrl != $"{LauncherConfig.GITHUB_MANIFEST_BASE_URL}/{Filename}"))
                return null;

            return Filename switch
            {
                "manifest-stable.json" => ReleaseChannels.STABLE,
                "manifest-beta.json" => ReleaseChannels.SNAPSHOT,
                _ => null
            };
        }
    }

    /// <summary>
    /// Copy the configured authority locations without retaining credentials in an operation selection.
    /// </summary>
    /// <returns>The nonsecret authority snapshot requiring a fresh configured feed lookup.</returns>
    public FeedInfo SnapshotAuthority() => new()
    {
        Repository = Repository, Filename = ReleaseManifestValidator.InternalRecipeFeedPath(Filename),
        R2ManifestUrl = RecipeUrl(R2ManifestUrl), GitHubManifestUrl = RecipeUrl(GitHubManifestUrl)
    };

    /// <summary>
    /// Compare configured authority locations independently of current credentials.
    /// </summary>
    /// <param name="other">The selected nonsecret authority snapshot.</param>
    /// <returns>True if every configured authority location matches, false otherwise.</returns>
    public bool HasSameAuthority(FeedInfo other)
    {
        FeedInfo current = SnapshotAuthority();
        FeedInfo selected = other.SnapshotAuthority();
        return current.Repository == selected.Repository && current.Filename == selected.Filename &&
            current.R2ManifestUrl == selected.R2ManifestUrl && current.GitHubManifestUrl == selected.GitHubManifestUrl;
    }

    /// <summary>
    /// Resolve the branch's recipe authority and current credentials without changing the stored configuration.
    /// </summary>
    /// <param name="environmentProvider">The current process environment.</param>
    /// <returns>A transient transport configuration.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the configured token environment variable is empty.</exception>
    public FeedInfo ForRecipeFeed(IEnvironmentProvider environmentProvider)
    {
        FeedInfo result = SnapshotAuthority();
        // Older launchers stored private feeds as owner/repo. Resolve that shorthand only to GitHub.
        if (result.Repository.TrimEnd('/').Split('/') is [var owner, var name] &&
            owner.Length > 0 && name.Length > 0 && name is not ("." or "..") &&
            owner.All(character => char.IsAsciiLetterOrDigit(character) || character == '-') &&
            name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))
        {
            result.Repository = $"https://github.com/{owner}/{name}";
        }
        result.Token = string.IsNullOrWhiteSpace(TokenEnvironmentVariable) ? Token
            : environmentProvider.GetEnvironmentVariable(TokenEnvironmentVariable)
                ?? throw new InvalidOperationException($"Token environment variable '{TokenEnvironmentVariable}' is not set.");
        if (!string.IsNullOrWhiteSpace(TokenEnvironmentVariable) && string.IsNullOrWhiteSpace(result.Token))
            throw new InvalidOperationException($"Token environment variable '{TokenEnvironmentVariable}' is empty.");
        return result;
    }

    private static string? RecipeUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;
        string path = ReleaseManifestValidator.InternalRecipeFeedPath(uri.AbsolutePath);
        return path == uri.AbsolutePath ? url : new UriBuilder(uri) { Path = path }.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Gets the direct public manifest URL for a source, if this is a public feed.
    /// </summary>
    /// <param name="source">The configured download source.</param>
    /// <returns>The direct URL, or null for a legacy repository feed.</returns>
    public string? GetManifestUrl(PatchDownloadSource source) => source switch
    {
        PatchDownloadSource.R2 => R2ManifestUrl,
        PatchDownloadSource.GitHub => GitHubManifestUrl,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    };
}
