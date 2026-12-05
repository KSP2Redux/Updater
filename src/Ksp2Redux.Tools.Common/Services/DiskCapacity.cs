namespace Ksp2Redux.Tools.Common.Services;

/// <summary>Format binary storage sizes consistently in the launcher and the transaction engine.</summary>
public static class DiskCapacity
{
    /// <summary>Format a byte count in the largest applicable binary unit.</summary>
    public static string Format(long bytes)
    {
        const long kibibyte = 1024;
        const long mebibyte = kibibyte * 1024;
        const long gibibyte = mebibyte * 1024;
        if (bytes >= gibibyte)
            return $"{(double)bytes / gibibyte:F1} GiB";
        if (bytes >= mebibyte)
            return $"{(double)bytes / mebibyte:F1} MiB";
        if (bytes >= kibibyte)
            return $"{(double)bytes / kibibyte:F1} KiB";
        return $"{bytes} B";
    }
}
