using System.Reflection;

namespace Ksp2Redux.Tools.Launcher.Services.Infrastructure;

public interface IAssemblyService
{
    // Interface to make wrappers of System.Reflection.Assembly
    // Only covers members that are currently used
    // Feel free to add other members if needed
    
    Stream? GetManifestResourceStream(string name);
    AssemblyName GetName();
    
    Version? GetVersion();
    /// <summary>Read the build label, including any preview suffix and source revision.</summary>
    /// <returns>The informational version embedded by the SDK, if present.</returns>
    string? GetInformationalVersion();
    Assembly? GetEntryAssembly();
}

public class ExecutingAssemblyService : IAssemblyService
{
#pragma warning disable RS0030
    
    public Stream? GetManifestResourceStream(string name)
        => Assembly.GetExecutingAssembly().GetManifestResourceStream(name);

    public AssemblyName GetName()
        => Assembly.GetExecutingAssembly().GetName();

    public Version? GetVersion()
        => Assembly.GetExecutingAssembly().GetName().Version;

    /// <inheritdoc />
    public string? GetInformationalVersion()
        => Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    public Assembly? GetEntryAssembly()
        => Assembly.GetEntryAssembly();

#pragma warning restore RS0030

    // Version comparisons use the numeric assembly version. Only the informational version distinguishes previews.
    internal static string DisplayVersion(IAssemblyService assembly, bool compact = false, string fallback = "?")
    {
        string? stamp = assembly.GetInformationalVersion();
        if (string.IsNullOrWhiteSpace(stamp))
            return assembly.GetVersion()?.ToString() ?? fallback;

        string[] parts = stamp.Split('+', 2);
        string label = parts[0].Replace("-preview.", " Preview ", StringComparison.Ordinal);
        if (parts.Length == 1 || parts[1].Length == 0)
            return label;
        string revision = parts[1];
        if (compact && revision.Length > 10)
            revision = revision[..10];
        return $"{label} ({revision})";
    }
}
