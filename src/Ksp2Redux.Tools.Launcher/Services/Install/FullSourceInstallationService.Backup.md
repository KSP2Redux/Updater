# Original backup adoption and legacy upgrades

Existing full-source catalogs retain their immutable original stock archive across
updates, repairs and uninstall. A complete canonical uninstall.zip can also be
adopted after verification against the selected publisher-pinned stock contract.
If the recorded ZIP has been deleted, repair can rebuild it from a verified stock
folder when backup retention is enabled. Repair preserves a ZIP that exists but
fails verification. On Linux, donor file contents must match the recorded hashes.
The launcher applies the recorded permission bits to restored files and directories
and leaves the donor's permissions alone. A partial legacy ZIP cannot serve as a canonical archive.

A feed-selected legacy upgrade is one install-plan job. InstallPlanService invokes
the existing UninstallStep through IInstallPlanService, then prepares and applies
a fresh full-source generation. FullSourceInstallationService holds its exclusive
coordinator lease throughout uninstall, preparation and application. GUI and CLI
use that same plan route; launch reservations fail while it holds the lease.

An upgrade from a legacy release preserves the current `Redux/Config` directory.
Legacy uninstall requires its snapshot before it reverts BundleConversion through its journal and unrecorded-edit
scan before restoring uninstall.zip, removes legacy additions and preserves mods.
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
