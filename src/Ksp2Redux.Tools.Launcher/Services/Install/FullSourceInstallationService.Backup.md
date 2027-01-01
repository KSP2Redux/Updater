# Original backup adoption and legacy upgrades

Stock backup retention defaults to off for new profiles. The first interactive
installation that offers this option shows the profile setting and both choices.
The space estimate follows the selected option. The launcher checks the selected
budget before copying or removing the old install. The choice stays with the
installation plan until commit, when the launcher saves it for this profile.
Cancellation and rollback leave the profile unchanged. Subsequent updates, repairs
and CLI installs use the profile preference without a prompt.

An older profile may contain an inferred `KeepStockBackup = false`. Only an
explicit choice sets `StockBackupChoiceMade`. Before a managed update or repair
would remove a verified archive on an undecided profile, ask once with Keep
selected. An unattended operation keeps the archive. If an older launcher
committed a removal without recording consent, reconciliation reattaches the
archive after checking the saved hash. A missing or mismatched ZIP never grants
permission to delete a replacement.

An installation without an archive records `BackupOmitted` in its catalog.
Launcher 0.6.5.3 rejects that record even though its format number is still 1.
Use a compatible launcher to restore stock or select an older game build.

When enabled the catalog pins the original
stock archive across updates and repairs. A complete canonical uninstall.zip can also be
adopted after verification against the selected publisher-pinned stock contract.
If the recorded ZIP has been deleted, repair can rebuild it from a verified stock
folder when backup retention is enabled. Repair preserves a ZIP that exists but
fails verification. On Linux, donor file contents must match the recorded hashes.
The launcher applies the recorded permission bits to restored files and directories
and leaves the donor's permissions alone. A partial legacy ZIP cannot serve as a canonical archive.

For large restores on Windows and Linux, up to four independent readers open
the same verified archive handle. Each reads a contiguous range of requested
files and checks their lengths and hashes during extraction. If independent
readers are unavailable, extraction uses the original stream. All readers stop
before rollback copies or cancellation cleanup start. A cancelled extraction
checks incomplete files against the held archive even if its name changed.

When restoring a ZIP on Windows, newly added files can move from the verified
extraction directory directly into place if the owner, group, access rules and
descriptor control match the destination's inheritance. Otherwise the launcher
copies into the destination directory, verifies that copy and consumes the
extracted file before the final rename. A restart can distinguish both cases
from an unrelated file that appeared before publication.

A feed-selected legacy upgrade is one install-plan job. InstallPlanService invokes
the existing UninstallStep through IInstallPlanService, then prepares and applies
a fresh full-source generation. FullSourceInstallationService holds its exclusive
coordinator lease throughout uninstall, preparation and application. GUI and CLI
use that same plan route; launch reservations fail while it holds the lease.

An upgrade from a legacy release preserves the current `Redux/Config` directory,
mod folders and BepInEx. If a live or archived loader conflicts with BepInEx,
the upgrade stops before uninstall. After a successful upgrade, files from the
rollback snapshot that cannot be identified as game content or a surviving
copy are kept separately. The launcher logs the preserved folder for review.
Legacy uninstall first checks that its snapshot covers the files it will remove.
The log identifies the temporary rollback folder when copying begins and reports
the verified path before uninstall. Before changing the game, the launcher
publishes `full-source-v1/<profile-id>/legacy-upgrade.json` atomically. It records
the profile, game folder, snapshot ID, file hashes including boot.config,
preserved folders and prior version. A directory name alone never authorizes
restoration. The upgrade stops if it cannot publish the record.

On restart, the coordinator resolves any pending transaction first. A committed
release wins. Otherwise, the window offers restoration even if the executable
is missing or the profile is inactive. Declining leaves that profile protected.
After approval the coordinator verifies the snapshot, records where mods are
parked, then moves the interrupted game aside before restoring the old folder.
This procedure can resume after either rename. The interrupted folder remains
available beside the restored game with a `-failed` suffix. Once the profile
has been saved successfully, the launcher retires its recovery record.

During a normal upgrade the legacy installer removes its own patch output.
It reverts BundleConversion through its journal and unrecorded-edit scan, then
restores uninstall.zip. Parking a directory or preference removes permission to
replace that path, including its descendants. Unexpected arrivals stop cleanup.
Only successfully extracted ZIP entries can be replaced during restoration.
Initial preparation requires the restored installation to match the complete pinned
stock contract before downloading the release recipe. It never downloads replacement
stock to repair a failed legacy restoration. A handled failure restores the previous
legacy installation when safe. To repair damaged originals inside its uninstall ZIP,
uninstall the legacy release, verify stock in Steam or Epic, then retry.
Unknown files never acquire ownership. The first full-source generation becomes the
baseline for subsequent updates.

New initial preparation no longer assembles a stock archive from legacy ZIP entries,
current installed bytes or journal overlays, and publishers no longer provide
LegacyOwnershipManifests. The generic archive readers and persisted coordinator
recovery shapes remain for interrupted operations created by older launchers;
they do not authorize a new legacy adoption.

Standalone regressions cover canonical adoption, queued uninstall ordering, failed
stock verification without recipe download, mod preservation, and native Windows
launch exclusion throughout uninstall and preparation. Whole-game timing and runtime
acceptance require an independently verified stock tree.
