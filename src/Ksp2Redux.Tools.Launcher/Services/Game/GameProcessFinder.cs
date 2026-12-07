using System.Diagnostics;
using System.IO.Abstractions;
using System.Text;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.Services.Game;

/// <summary>
/// Finds KSP2 running through Wine or Proton.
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
                        if (IsGameCommand(command))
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

    /// <summary>
    /// Lists the ids of running KSP2 processes, read from ps.
    /// </summary>
    /// <returns>The process ids, empty when the game is not running or ps could not be run.</returns>
    public static IReadOnlyList<int> FindUnderWine()
    {
        try
        {
            using var ps = Process.Start(new ProcessStartInfo("/bin/ps", "-axo pid=,comm=")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            });
            if (ps is null)
            {
                return [];
            }

            var listing = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit();
            return ParseWineListing(listing);
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Picks the KSP2 processes out of a ps listing of process ids and command names.
    /// </summary>
    /// <param name="listing">Lines of a pid, whitespace, then the command name.</param>
    /// <returns>The ids of the lines whose command is KSP2_x64.exe, by macOS or Windows path, or the native KSP2.app.</returns>
    public static IReadOnlyList<int> ParseWineListing(string listing)
    {
        List<int> found = [];
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = line.IndexOfAny([' ', '\t']);
            if (split <= 0 || !int.TryParse(line[..split], out var pid))
            {
                continue;
            }

            var command = line[split..].Trim();
            if (IsGameCommand(command))
            {
                found.Add(pid);
            }
        }

        return found;
    }

    private static bool IsGameCommand(string command) =>
        command.AsSpan(command.LastIndexOfAny(['/', '\\']) + 1).Equals(Ksp2Install.KSP2_EXE_NAME, StringComparison.OrdinalIgnoreCase) ||
        command.Contains($"/{Ksp2Install.MAC_APP_NAME}/Contents/MacOS/", StringComparison.Ordinal);
}
