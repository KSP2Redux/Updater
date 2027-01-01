using System.ComponentModel;
using Spectre.Console.Cli;

namespace Ksp2Redux.Tools.Cli.Settings;

/// <summary>
/// Settings for the command that starts the game.
/// </summary>
public sealed class LaunchSettings : BaseInstallSettings
{
    /// <summary>
    /// Gets a value indicating whether to block until the game exits.
    /// </summary>
    [CommandOption("--wait")]
    [Description("Wait for a directly launched game to exit and report its exit code. Steam launches return after startup or timeout.")]
    public bool ShouldWait { get; init; }
}
