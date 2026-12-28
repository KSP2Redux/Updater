using Ksp2Redux.Tools.Common.Restoration;

namespace Ksp2Redux.Tools.Launcher.Services.Infrastructure;

public interface IOperatingSystemService
{
    bool IsLinux();

    bool IsMacOS();

    /// <summary>
    /// Gets whether this is macOS on Apple Silicon, where the native Unix install adapter is available.
    /// </summary>
    bool IsNativeMacOS();

    bool IsWindows();
}

public class OperatingSystemService : IOperatingSystemService
{
#pragma warning disable RS0030
    public bool IsLinux() => OperatingSystem.IsLinux();

    public bool IsMacOS() => OperatingSystem.IsMacOS();

    public bool IsNativeMacOS() => OperatingSystem.IsMacOS() && StockArchive.IsNativeUnixHost;

    public bool IsWindows() => OperatingSystem.IsWindows();
#pragma warning restore RS0030
}

public static class OperatingSystemServiceExtensions
{
    /// <summary>
    /// Gets whether full-source installs use the native Unix adapter, on Linux or on Apple Silicon macOS.
    /// </summary>
    public static bool IsNativeUnix(this IOperatingSystemService os) => os.IsLinux() || os.IsNativeMacOS();
}
