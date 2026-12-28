using System.Security.Cryptography;
using System.Text.Json;

namespace Ksp2Redux.Tools.Common.Models;

/// <summary>
/// The small feed entry of an Omni release. The complete <see cref="FullSourceReleaseDescriptor"/> with its file lists
/// is a separate hosted file, pinned here by length and SHA-256 and read only for the release being installed.
/// </summary>
/// <param name="ReleaseId">The immutable release selector.</param>
/// <param name="TargetManifestSha256">The published target contract digest.</param>
/// <param name="NormalizedTargetManifestSha256">The digest that installed catalogs record for this release.</param>
/// <param name="DownloadBytes">The artifact and pack bytes used for planning.</param>
/// <param name="R2DescriptorUrl">The HTTPS descriptor URL on the primary source.</param>
/// <param name="GitHubDescriptorUrl">The HTTPS descriptor URL on the backup source.</param>
/// <param name="DescriptorSize">The descriptor's exact byte length.</param>
/// <param name="DescriptorSha256">The descriptor's SHA-256.</param>
public sealed record FullSourceReleaseReference(string ReleaseId, string TargetManifestSha256,
    string NormalizedTargetManifestSha256, long DownloadBytes, string R2DescriptorUrl, string GitHubDescriptorUrl,
    long DescriptorSize, string DescriptorSha256)
{
    /// <summary>The hosted descriptor's file name.</summary>
    public const string DESCRIPTOR_NAME = "descriptor.json";

    /// <summary>The largest descriptor the launcher reads.</summary>
    public const int MAX_DESCRIPTOR_BYTES = 16 * 1024 * 1024;

    /// <summary>
    /// Write a hosted release's descriptor file and the feed entry that points to it.
    /// </summary>
    /// <param name="patch">The release with its complete descriptor and final artifact URLs.</param>
    /// <param name="r2Url">The descriptor URL on the primary source.</param>
    /// <param name="githubUrl">The descriptor URL on the backup source.</param>
    /// <returns>The feed entry and the descriptor file's bytes, which are the same for the same release.</returns>
    /// <exception cref="InvalidDataException">Thrown when the release or a URL is invalid.</exception>
    public static (ReleasePatch Entry, byte[] Descriptor) Create(ReleasePatch patch, string r2Url, string githubUrl)
    {
        var descriptor = patch.FullSource ?? throw new InvalidDataException("Only an Omni release has a descriptor.");
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(descriptor);
        var entry = patch with
        {
            FullSource = null,
            Omni = new FullSourceReleaseReference(descriptor.ReleaseId, descriptor.TargetManifestSha256,
                descriptor.GetNormalizedTargetManifestSha256(), descriptor.DownloadBytes, r2Url, githubUrl,
                json.Length, Convert.ToHexString(SHA256.HashData(json)))
        };
        ReleaseManifestValidator.ValidatePatch(entry);
        return (entry, json);
    }

    /// <summary>
    /// Verify a downloaded descriptor against this entry.
    /// </summary>
    /// <param name="json">The downloaded bytes.</param>
    /// <returns>The descriptor, whose contracts the feed validator still has to check.</returns>
    /// <exception cref="InvalidDataException">Thrown when the file is not the one this entry names.</exception>
    public FullSourceReleaseDescriptor Read(byte[] json)
    {
        if (json.Length != DescriptorSize ||
            !Convert.ToHexString(SHA256.HashData(json)).Equals(DescriptorSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The release descriptor differs from the length or SHA-256 in the release feed.");
        var descriptor = JsonSerializer.Deserialize<FullSourceReleaseDescriptor>(json)
            ?? throw new InvalidDataException("The release descriptor is null.");
        if (descriptor.ReleaseId != ReleaseId || descriptor.DownloadBytes != DownloadBytes ||
            descriptor.TargetManifestSha256 != TargetManifestSha256 ||
            descriptor.GetNormalizedTargetManifestSha256() != NormalizedTargetManifestSha256)
            throw new InvalidDataException("The release descriptor describes a different release than its feed entry.");
        return descriptor;
    }
}
