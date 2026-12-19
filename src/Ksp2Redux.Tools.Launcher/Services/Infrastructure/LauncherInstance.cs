using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ksp2Redux.Tools.Launcher.Services.Infrastructure;

public static class LauncherInstance
{
    private const string MUTEX_NAME = "Ksp2Redux.Launcher.Running";

    // Off Windows a named mutex is scoped to the Unix session by default, so a launcher opened from
    // Finder or a desktop menu and the CLI run from a terminal would not see each other.
    private static readonly NamedWaitHandleOptions UnixScope = new() { CurrentSessionOnly = false };
    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    internal static bool SameExecutable(string? actualPath, string expectedPath) =>
        string.Equals(actualPath, expectedPath, IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static bool IsUpdateParent(Process parent, string expectedExecutable) =>
        !parent.HasExited && SameExecutable(parent.MainModule?.FileName, expectedExecutable);

    /// <summary>Reserve the launcher and its installations until the returned handle is disposed.</summary>
    /// <param name="updateParent">The launcher process being replaced during a self-update, if any.</param>
    /// <param name="parentExecutable">The predecessor's executable from the update arguments.</param>
    /// <returns>The reservation, or null if another writer is already running.</returns>
    public static IDisposable? TryReserve(int? updateParent = null, string? parentExecutable = null) =>
        TryReserve(MUTEX_NAME, updateParent, parentExecutable);

    // An update can share the parent's marker while replacing it. If recovery blocks
    // that replacement, only the last launcher left may open a window and save settings.
    internal static IDisposable? TryReserveAfterFailedUpdate(IDisposable handoff, string name = MUTEX_NAME)
    {
        handoff.Dispose();
        return TryReserve(name);
    }

    internal static IDisposable? TryReserve(string name, int? updateParent = null, string? parentExecutable = null)
    {
        // Creation is the atomic check. Holding the handle without taking thread ownership
        // keeps the marker alive even when an async command finishes on a different thread.
        bool createdNew;
        var marker = IsWindows
            ? new Mutex(false, name, out createdNew)
            : new Mutex(false, name, UnixScope, out createdNew);
        if (createdNew) return marker;
        if (updateParent is { } pid && !string.IsNullOrWhiteSpace(parentExecutable))
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                if (IsUpdateParent(parent, parentExecutable))
                    return marker;
            }
            catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // The predecessor can exit before the replacement opens its process handle.
            }
        }
        marker.Dispose();
        // If the predecessor exited during handoff, our handle may have been its last one.
        // Retry once as an ordinary writer in case another process already holds the marker.
        return updateParent.HasValue ? TryReserve(name) : null;
    }
}
