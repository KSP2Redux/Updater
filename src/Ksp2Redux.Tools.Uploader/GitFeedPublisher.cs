using System.Diagnostics;
using System.Text;

namespace Ksp2Redux.Tools.Uploader;

/// <summary>
/// Publishes one feed file as a normal fast-forward Git push over smart HTTPS. The GitHub Contents and Blob APIs
/// reject payloads that the rolling internal feed outgrows, while Git accepts them.
/// </summary>
/// <remarks>
/// Credentials live only in the environment of each Git child process, scoped to https://github.com/. They never
/// reach arguments, configuration files, remote URLs or output, and redirects are not followed.
/// </remarks>
internal sealed class GitFeedPublisher
{
    private const int MAX_ATTEMPTS = 4;
    private const string BASE_REF = "refs/feed-publication/base";
    private static readonly TimeSpan GIT_TIMEOUT = TimeSpan.FromMinutes(15);

    private readonly string _remote;
    private readonly string _branch;
    private readonly string? _token;

    /// <param name="remote">The remote URL or local path. Production passes the repository's https://github.com URL.</param>
    /// <param name="branch">The short branch name to fast-forward.</param>
    /// <param name="token">The process-local credential, or null for a remote that needs none.</param>
    internal GitFeedPublisher(string remote, string branch, string? token)
    {
        if (string.IsNullOrWhiteSpace(branch) || branch.StartsWith('-') || branch.Contains("..", StringComparison.Ordinal) ||
            branch.Any(c => char.IsControl(c) || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\'))
            throw new InvalidDataException("The feed branch name is not usable.");
        _remote = remote;
        _branch = branch;
        _token = string.IsNullOrEmpty(token) ? null : token;
    }

    internal static string GitHubRemote(string owner, string repo) =>
        $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}.git";

    /// <summary>
    /// Fail before any release asset is published when Git is missing or the branch cannot be read.
    /// </summary>
    internal async Task PreflightAsync()
    {
        await RunAsync(null, ["--version"]);
        string tip = (await RunAsync(null, ["ls-remote", "--heads", _remote, $"refs/heads/{_branch}"])).Trim();
        if (tip.Length == 0)
            throw new InvalidOperationException($"The feed branch '{_branch}' does not exist on the remote.");
    }

    /// <summary>
    /// Commit the feed to a single-parent commit on the branch tip and push it without force.
    /// </summary>
    /// <param name="path">The repository-relative feed path. Only this path changes.</param>
    /// <param name="content">The complete UTF-8 feed content.</param>
    /// <param name="expectedBlob">The Git blob ID read with the feed the content was derived from, or null when it was absent.</param>
    /// <param name="message">The commit message.</param>
    /// <returns>The pushed commit ID, verified on the remote.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the feed changed since it was read.</exception>
    internal async Task<string> PublishAsync(string path, byte[] content, string? expectedBlob, string message)
    {
        if (path.StartsWith('/') || path.StartsWith('-') || path.Split('/').Any(s => s is "" or "." or ".." || s.Contains('\\')))
            throw new InvalidDataException("The feed path is not a plain repository-relative path.");
        string directory = Path.Combine(Path.GetTempPath(), $"ksp2redux-feed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string git = Path.Combine(directory, "repo");
            string index = Path.Combine(directory, "index");
            string payload = Path.Combine(directory, "feed.bin");
            await File.WriteAllBytesAsync(payload, content);
            var environment = new Dictionary<string, string> { ["GIT_DIR"] = git, ["GIT_INDEX_FILE"] = index };
            await RunAsync(environment, ["init", "--quiet", "--bare", "--template=", git]);
            string blob = (await RunAsync(environment, ["hash-object", "-w", "--no-filters", payload])).Trim();

            for (int attempt = 1; ; attempt++)
            {
                await RunAsync(environment, ["fetch", "--quiet", "--no-tags", "--depth=1", "--filter=blob:none",
                    _remote, $"+refs/heads/{_branch}:{BASE_REF}"]);
                string baseCommit = (await RunAsync(environment, ["rev-parse", "--verify", BASE_REF])).Trim();
                var (found, currentBlob) = await TryRunAsync(environment, ["rev-parse", "--verify", "--quiet", $"{BASE_REF}:{path}"]);
                currentBlob = found ? currentBlob.Trim() : null!;
                if (currentBlob == blob)
                    return baseCommit; // Already published, for example by an earlier attempt that lost its reply.

                if (!string.Equals(currentBlob, expectedBlob, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"The live feed {path} changed after it was read. Nothing was pushed; rerun the publication to include the new content.");

                await RunAsync(environment, ["read-tree", baseCommit]);
                await RunAsync(environment, ["update-index", "--add", "--cacheinfo", $"100644,{blob},{path}"]);
                // Unchanged blobs stay on the remote. The replacement blob was written above.
                string tree = (await RunAsync(environment, ["write-tree", "--missing-ok"])).Trim();
                var identity = new Dictionary<string, string>(environment)
                {
                    ["GIT_AUTHOR_NAME"] = "Ksp2Redux Uploader", ["GIT_AUTHOR_EMAIL"] = "uploader@users.noreply.github.com",
                    ["GIT_COMMITTER_NAME"] = "Ksp2Redux Uploader", ["GIT_COMMITTER_EMAIL"] = "uploader@users.noreply.github.com",
                };
                string commit = (await RunAsync(identity, ["commit-tree", tree, "-p", baseCommit, "-m", message])).Trim();

                var (pushed, output) = await TryRunAsync(environment,
                    ["push", "--porcelain", "--no-verify", _remote, $"{commit}:refs/heads/{_branch}"]);
                if (pushed)
                {
                    if (output.Split('\n').Any(line => line.StartsWith('+') || line.StartsWith('!')))
                        throw new InvalidOperationException("Git reported a non-fast-forward update of the feed branch.");
                    await VerifyAsync(environment, commit);
                    return commit;
                }
                // A rejected fast-forward means the branch moved. Retry on the new tip: the next pass still
                // refuses to continue unless the feed blob itself is the one the content was derived from.
                if (attempt >= MAX_ATTEMPTS)
                    throw new InvalidOperationException($"The feed push failed after {attempt} attempts. {Truncate(output)}");
            }
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private async Task VerifyAsync(Dictionary<string, string> environment, string commit)
    {
        string tip = (await RunAsync(environment, ["ls-remote", _remote, $"refs/heads/{_branch}"])).Trim();
        if (tip.StartsWith(commit, StringComparison.Ordinal))
            return;
        // Another writer may already have advanced the branch. The commit must then be in its history.
        await RunAsync(environment, ["fetch", "--quiet", "--no-tags", "--depth=256", "--filter=blob:none",
            _remote, $"+refs/heads/{_branch}:{BASE_REF}"]);
        var (ancestor, _) = await TryRunAsync(environment, ["merge-base", "--is-ancestor", commit, BASE_REF]);
        if (!ancestor)
            throw new InvalidOperationException("The pushed feed commit could not be verified on the remote branch.");
    }

    private async Task<string> RunAsync(Dictionary<string, string>? environment, string[] arguments)
    {
        var (success, output) = await TryRunAsync(environment, arguments);
        if (!success)
            throw new InvalidOperationException($"git {arguments[0]} failed. {Truncate(output)}");
        return output;
    }

    private async Task<(bool Success, string Output)> TryRunAsync(Dictionary<string, string>? environment, string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        ConfigureEnvironment(start.Environment, environment);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception failure)
        {
            throw new InvalidOperationException("Git is not available on this machine.", failure);
        }
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(GIT_TIMEOUT);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"git {arguments[0]} timed out.");
        }
        string text = await output;
        string errors = await error;
        return (process.ExitCode == 0, Redact(process.ExitCode == 0 ? text : $"{errors}{text}"));
    }

    private void ConfigureEnvironment(IDictionary<string, string?> target, Dictionary<string, string>? extra)
    {
        foreach (string name in target.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
                     key is "SSH_ASKPASS" or "SSH_ASKPASS_REQUIRE" or "GCM_INTERACTIVE").ToList())
            target.Remove(name);
        target["GIT_TERMINAL_PROMPT"] = "0";
        target["GCM_INTERACTIVE"] = "never";
        // User-level configuration could rewrite URLs, add headers or run hooks. System configuration stays, since
        // Git for Windows keeps its TLS backend and certificates there.
        target["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        var config = new List<(string Key, string Value)>
        {
            ("credential.helper", ""), ("http.followRedirects", "false"), ("core.autocrlf", "false"),
            ("core.safecrlf", "false"), ("core.fsmonitor", "false"), ("gc.auto", "0"), ("fetch.fsckObjects", "false"),
            ("advice.detachedHead", "false"),
        };
        if (_token is not null)
            config.Add(("http.https://github.com/.extraheader",
                $"Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{_token}"))}"));
        target["GIT_CONFIG_COUNT"] = config.Count.ToString();
        for (int i = 0; i < config.Count; i++)
        {
            target[$"GIT_CONFIG_KEY_{i}"] = config[i].Key;
            target[$"GIT_CONFIG_VALUE_{i}"] = config[i].Value;
        }
        foreach (var (key, value) in extra ?? [])
            target[key] = value;
    }

    private string Redact(string text)
    {
        if (_token is null)
            return text;
        string header = Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{_token}"));
        return text.Replace(header, "***").Replace(_token, "***");
    }

    private static string Truncate(string text) => text.Length <= 600 ? text.Trim() : text[..600].Trim() + "...";

    private static void DeleteDirectory(string directory)
    {
        for (int attempt = 0; attempt < 3 && Directory.Exists(directory); attempt++)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}
