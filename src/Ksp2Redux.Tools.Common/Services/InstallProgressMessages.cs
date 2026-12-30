namespace Ksp2Redux.Tools.Common.Services;

// The worker retains its English text for CLI callers and diagnostics.
internal readonly record struct InstallProgressMessage(string English, string? ResourceKey = null, object[]? Arguments = null);

internal static class InstallProgressMessages
{
    private static readonly Dictionary<string, InstallProgressMessage> Known = new(StringComparer.Ordinal);

    internal static readonly InstallProgressMessage PreparingInstall = Register("Install.Progress.PreparingInstall", "Preparing the install");
    internal static readonly InstallProgressMessage ExtractingPatchEntries = Register("Install.Progress.ExtractingPatchEntries", "Extracting patch entries");
    internal static readonly InstallProgressMessage ApplyingPatches = Register("Install.Progress.ApplyingPatches", "Applying patches");
    internal static readonly InstallProgressMessage CheckingReleasePacksAndRecipeInputs = Register("Install.Progress.CheckingReleasePacksAndRecipeInputs", "Checking release packs and recipe inputs");
    internal static readonly InstallProgressMessage BuildingGameFiles = Register("Install.Progress.BuildingGameFiles", "Building game files");
    internal static readonly InstallProgressMessage RecheckingRecipeSources = Register("Install.Progress.RecheckingRecipeSources", "Rechecking recipe sources");
    internal static readonly InstallProgressMessage VerifyingStagedGameFiles = Register("Install.Progress.VerifyingStagedGameFiles", "Verifying the staged game files");
    internal static readonly InstallProgressMessage CheckingZipIntegrity = Register("Install.Progress.CheckingZipIntegrity", "Checking zip integrity");
    internal static readonly InstallProgressMessage VerifyingStockZipEntries = Register("Install.Progress.VerifyingStockZipEntries", "Verifying stock ZIP entries");
    internal static readonly InstallProgressMessage WritingStockRecoveryZip = Register("Install.Progress.WritingStockRecoveryZip", "Writing the stock recovery ZIP");
    internal static readonly InstallProgressMessage RemovingRollbackData = Register("Install.Progress.RemovingRollbackData", "Removing rollback data");
    internal static readonly InstallProgressMessage RemovingTemporarySourceFiles = Register("Install.Progress.RemovingTemporarySourceFiles", "Removing temporary source files");
    internal static readonly InstallProgressMessage PreparingInstallationAndRollbackFiles = Register("Install.Progress.PreparingInstallationAndRollbackFiles", "Preparing the new installation and rollback files");
    internal static readonly InstallProgressMessage CheckingPublicationCandidates = Register("Install.Progress.CheckingPublicationCandidates", "Checking publication candidates");
    internal static readonly InstallProgressMessage CheckingRollbackCandidates = Register("Install.Progress.CheckingRollbackCandidates", "Checking rollback candidates");
    internal static readonly InstallProgressMessage WritingGameFiles = Register("Install.Progress.WritingGameFiles", "Writing game files");
    internal static readonly InstallProgressMessage CheckingInstalledFilePathsAndSizes = Register("Install.Progress.CheckingInstalledFilePathsAndSizes", "Checking installed file paths and sizes");
    internal static readonly InstallProgressMessage VerifyingTemporaryFilesForCleanup = Register("Install.Progress.VerifyingTemporaryFilesForCleanup", "Verifying temporary files for cleanup");
    internal static readonly InstallProgressMessage VerifyingInstalledRelease = Register("Install.Progress.VerifyingInstalledRelease", "Verifying the installed release");
    internal static readonly InstallProgressMessage VerifyingCurrentInstallation = Register("Install.Progress.VerifyingCurrentInstallation", "Verifying the current installation");
    internal static readonly InstallProgressMessage ScanningStockBundles = Register("Install.Progress.ScanningStockBundles", "Scanning stock bundles");
    internal static readonly InstallProgressMessage WritingConvertedBundleCopies = Register("Install.Progress.WritingConvertedBundleCopies", "Writing converted bundle copies");
    internal static readonly InstallProgressMessage ConvertingCloudTextures = Register("Install.Progress.ConvertingCloudTextures", "Converting cloud textures");

    internal static readonly InstallProgressMessage SourceFilesVerified = Register("Install.Progress.SourceFilesVerified", "Source files verified. Building game files...");
    internal static readonly InstallProgressMessage ReconstructionComplete = Register("Install.Progress.ReconstructionComplete", "Reconstruction complete. Rechecking recipe sources...");
    internal static readonly InstallProgressMessage NewGameFilesBuilt = Register("Install.Progress.NewGameFilesBuilt", "New game files built. Checking them before installation...");
    internal static readonly InstallProgressMessage StagedGameFilesVerified = Register("Install.Progress.StagedGameFilesVerified", "The staged game files are verified.");
    internal static readonly InstallProgressMessage BackupCreated = Register("Install.Progress.BackupCreated", "Backup created. Checking its contents...");
    internal static readonly InstallProgressMessage BackupContentsVerified = Register("Install.Progress.BackupContentsVerified", "Backup contents verified. Checking zip integrity...");
    internal static readonly InstallProgressMessage PreparingCleanupInventory = Register("Install.Progress.PreparingCleanupInventory", "Preparing the cleanup inventory...");
    internal static readonly InstallProgressMessage CheckingCleanupFiles = Register("Install.Progress.CheckingCleanupFiles", "Checking the temporary files and rollback data before cleanup...");
    internal static readonly InstallProgressMessage CleanupFilesChecked = Register("Install.Progress.CleanupFilesChecked", "Cleanup files checked. Rechecking the recovery ZIP before removal...");
    internal static readonly InstallProgressMessage RemovingTemporaryFiles = Register("Install.Progress.RemovingTemporaryFiles", "Removing temporary files used during installation...");
    internal static readonly InstallProgressMessage CheckingZipIntegrityEvent = Register("Install.Progress.CheckingZipIntegrityEvent", "Checking zip integrity...");
    internal static readonly InstallProgressMessage CheckingInstallationBeforeStaging = Register("Install.Progress.CheckingInstallationBeforeStaging", "Checking the current installation before staging...");
    internal static readonly InstallProgressMessage PreparingInstallationAndRollbackFilesEvent = Register("Install.Progress.PreparingInstallationAndRollbackFilesEvent", "Preparing the new installation and rollback files...");
    internal static readonly InstallProgressMessage TransactionStagingComplete = Register("Install.Progress.TransactionStagingComplete", "Transaction staging complete. Rechecking the current game files...");
    internal static readonly InstallProgressMessage WritingGameFilesEvent = Register("Install.Progress.WritingGameFilesEvent", "Writing game files...");
    internal static readonly InstallProgressMessage CheckingInstalledGameFiles = Register("Install.Progress.CheckingInstalledGameFiles", "Checking the installed game files...");

    internal static readonly InstallProgressMessage Files = Register("Install.Progress.Units.Files", "files");
    internal static readonly InstallProgressMessage Mebibytes = Register("Install.Progress.Units.Mebibytes", "MiB");
    internal static readonly InstallProgressMessage Entries = Register("Install.Progress.Units.Entries", "entries");
    internal static readonly InstallProgressMessage Paths = Register("Install.Progress.Units.Paths", "paths");
    internal static readonly InstallProgressMessage Packs = Register("Install.Progress.Units.Packs", "packs");
    internal static readonly InstallProgressMessage Bundles = Register("Install.Progress.Units.Bundles", "bundles");

    // Adapt callbacks which take only English text, including the public Common progress API.
    internal static InstallProgressMessage FromEnglish(string text) =>
        Known.TryGetValue(text, out var message) ? message : new(text);

    private static InstallProgressMessage Register(string resourceKey, string english)
    {
        var message = new InstallProgressMessage(english, resourceKey);
        Known.Add(english, message);
        return message;
    }
}
