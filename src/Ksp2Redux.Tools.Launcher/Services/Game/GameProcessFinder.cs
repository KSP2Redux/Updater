using System.Diagnostics;
using System.IO.Abstractions;
using System.Text;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.Services.Game;

/// <summary>
/// Finds KSP2 running natively on macOS or through Wine or Proton.
/// </summary>
// Under Wine every process is named "wine" to .NET, but ps reports the Windows program as the command.
public static class GameProcessFinder
{
    internal static IReadOnlyList<int> FindUnderProton(IFileSystem fileSystem)
    {
        List<int> found = [];
        var argv = new byte[4096];
        foreach (string directory in fileSystem.Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(fileSystem.Path.GetFileName(directory), out int pid))
                continue;
            try
            {
                using Stream input = fileSystem.File.OpenRead(fileSystem.Path.Combine(directory, "cmdline"));
                int length = 0;
                while (length < argv.Length)
                {
                    int read = input.Read(argv, length, argv.Length - length);
                    if (read == 0)
                        break;
                    int separator = Array.IndexOf(argv, (byte)0, length, read);
                    if (separator >= 0)
                    {
                        // Unity can rename its main thread after Wine has started the Windows executable.
                        string command = Encoding.UTF8.GetString(argv, 0, separator);
                        if (IsWindowsGame(command))
                            found.Add(pid);
                        break;
                    }
                    length += read;
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A process can exit during inspection, and other accounts may be hidden.
            }
        }
        return found;
    }

    /// <summary>Finds native and Wine players using the untruncated executable paths from macOS ps.</summary>
    /// <returns>The process ids and which players use Wine.</returns>
    /// <exception cref="IOException">The process list could not be inspected reliably.</exception>
    public static IReadOnlyList<(int Pid, bool UnderWine)> FindOnMacOS()
    {
        try
        {
            using var ps = Process.Start(new ProcessStartInfo("/bin/ps", "-axww -o pid=,comm=")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            }) ?? throw new IOException("Could not start /bin/ps.");
            var listing = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit();
            if (ps.ExitCode != 0 || string.IsNullOrWhiteSpace(listing))
                throw new IOException($"Could not inspect macOS processes (ps exit code {ps.ExitCode}).");
            return ParseMacListing(listing);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new IOException($"Could not inspect macOS processes: {ex.Message}", ex);
        }
    }

    /// <summary>Extracts both kinds of KSP2 players from a macOS process listing.</summary>
    /// <param name="listing">Lines of a pid, whitespace, then the command name.</param>
    /// <returns>The ids of the Wine or native KSP2 players.</returns>
    public static IReadOnlyList<int> ParseWineListing(string listing) =>
        ParseMacListing(listing).Select(game => game.Pid).ToList();

    internal static IReadOnlyList<(int Pid, bool UnderWine)> ParseMacListing(string listing)
    {
        List<(int, bool)> found = [];
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = line.IndexOfAny([' ', '\t']);
            if (split <= 0 || !int.TryParse(line[..split], out int pid) || pid <= 1)
                continue;

            var command = line[split..].Trim();
            if (IsWindowsGame(command))
                found.Add((pid, true));
            else if (command.EndsWith("/" + Ksp2Install.NativeMacExecutable, StringComparison.Ordinal) ||
                     command.EndsWith("/" + Ksp2Install.MacBundleExecutable, StringComparison.Ordinal))
                found.Add((pid, false));
        }
        return found;
    }

    private static bool IsWindowsGame(string command) =>
        command.AsSpan(command.LastIndexOfAny(['/', '\\']) + 1).Equals(Ksp2Install.KSP2_EXE_NAME, StringComparison.OrdinalIgnoreCase);
}
