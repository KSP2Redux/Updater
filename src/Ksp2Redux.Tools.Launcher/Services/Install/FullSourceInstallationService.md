# Full-source launcher coordination, version 1

`FullSourceInstallationService` is the production coordinator shared by the
GUI install-plan service, Settings uninstall, CLI `full-source`, startup inspection
and launch guards. Both normal containers register it. Legacy mutation remains guarded.
This moves installation coordination forward. It does not complete Omnipatching or
enable unauthenticated local release installation.

New installations default to leaving the stock ZIP off. Explicit choices are preserved.
The launcher still keeps temporary rollback files until it verifies and commits the new game.
Turning retention off removes only the previously verified ZIP after a successful Omni
install or update. Repair and updates can use a verified stock folder or a separate Steam
download. Turning retention back on requires verified originals to build the ZIP.
When retention is re-enabled, the launcher can reuse the exact ZIP kept after a
previous uninstall. It checks the recorded stock contract and size before downloading
and verifies the full archive hash before moving the ZIP back. Without that backup
it requests the original storefront files before preparing packs. Save and craft
backups use their own policy.

The recipe verifies closed output files. The coordinator and transaction engine
check the transferred source before mutation. A live, single-use prepared target binds its exact path,
manifest and open receipt, so handing it to the coordinator needs no extra read of the
whole stage. Independently supplied targets still require complete verification.
Linux moves additions into transaction storage and checks their hashes during the move.
New Windows operations publish additions directly from the private source and stage
replacements and their undo separately. This includes stock restored from a
launcher-owned copy of an external installation. Existing operations without the optional
`ChangedFileStaging` field retain version-one plan digests and recovery. The false
default is omitted during canonical serialization so old envelopes still round-trip.
Windows terminal source/engine payload retirement now follows the existing coordinator
and engine lifecycle. See [the storage contract](FullSourceInstallationService.Storage.md).
Preparation caches and stock restore staging remain separate peak disk costs.

## Authentication and inputs

`IFullSourcePreparationService` is a required independent boundary. A production
implementation must authenticate release identity, channel, the complete manifest and
boot.config settings against its publisher trust configuration. It must separately
establish the original complete storefront contract and known initial conversion
ownership. Source file hashes and a local catalog checksum are not authentication.

The production `FullSourcePreparationService` now uses configured HTTPS/GitHub authority metadata
and reconstructs exact packs against publisher-curated stock definitions. Details and authentication
limitations are in `Documentation/Omnipatching/LAUNCHER-PREPARATION.md` in the game checkout.
The launcher fills each free download slot as soon as a pack finishes. All transfers share
the configured limit, disk reservations and byte progress. Within a recipe, indices with the
same checksum share one verified download and count once toward transfer bytes. Each index
still receives its own path entry for reconstruction. A failed transfer cancels the remaining
workers before the preparation lease is released.

On a fresh Windows or Linux install, the launcher can start building files during
the downloads. It waits for and verifies every pack needed for the next file
before opening that output. If the user wants a stock backup, the launcher can
also start writing it once the original files and disk budget have passed their
checks. This requires a private stage on the game volume and no explicit file
or directory exclusions. The receipt covers both the stage and the ZIP.

Cancellation finishes the current game file so cleanup can recognize its complete
contents. A failed download, build or backup stops the other workers. They all
exit before the stage is released. A failed download still reports whether the
user can retry through another mirror. The game folder stays untouched during
reconstruction.

Windows game recipes with embedded prepatches use the same packages and byte contracts on Windows
and Linux. On Linux the coordinator records existing POSIX permissions in the stock and installation
contracts after verifying the publisher's bytes. Retained directories such as a player's Redux folder
keep their validated modes. Repair recreates missing files and directories with their last published
modes. New files and directories get owner-only permissions.
The publisher's target digest still identifies the release in the feed and launcher.
Local JSON, arbitrary ZIPs and catalog digests never supply release authority. Coordinator fixtures
remain separate from production authentication evidence.

Initial conversion requires verified pristine stock and independently known ownership.
When multiple storefronts are possible, the launcher checks the original executable
before starting large parallel reads. A mismatch names the affected path when it can
be identified. An unowned file that differs from the release stops the install before
the release downloads. An exact unowned match stays outside launcher ownership.

Legacy Redux upgrades keep one coordinator reservation through preflight, uninstall,
stock verification, installation and rollback. Preflight checks the recipe's required
cache files and budgets a cold rebuild if any are missing or damaged.

Managed updates check for unowned path conflicts and a missing or truncated pinned ZIP
before requesting the recipe. Before downloading packs, the launcher checks the live
generation even when the recipe uses a separate stock folder. Immediate application
checks the installation ID, root, release and ownership manifest against the preflight
result under the coordinator lock. A retry after rollback
can use that check to select a stock recipe if the entire storefront contract matches.
Explicit Repair can replace a missing backup. It stops before downloading if a file
has replaced an owned directory or a folder now occupies a file path. It compares the installed files with
the desired release, then records the actual surviving owned files under the installation
lock so rollback can restore them. The engine checks the undo inputs and verifies the
current generation again before publication. A changed Unix directory mode stops
preparation with the path and expected permissions. Repair can restore a missing
directory but cannot change permissions on a surviving shared directory.

A build publishes an update from the build it follows, so skipped builds leave no direct
update. The launcher then looks for the shortest chain of published updates in the same
feed and channel, starting at the installed build. It downloads all their recipes and
combines them into one that reads only the installed files. Files that change several
times are built once, and packs that only a skipped build needed are not downloaded.
Each recipe must match the digest in its own release, and the staged files must match the
selected release. The chain is looked up again in the fresh feed before the stage is applied.

The launcher uses the release's stock recipe instead if the feed no longer lists the
installed build, if no chain reaches the selected build, or if a recipe in the chain is
missing, damaged or cannot be combined. Going back to an older build and repairing always
use the stock recipe. A connection problem is reported and does not switch to it.

For stock-based updates and repairs on Windows and portable Linux installations,
preparation retains matching files in place. It requests only the packs needed for
the remaining files and checks retained files again under the coordinator lock.
On Linux the comparison includes the permissions the installed files must have.
When the embedded prepatch recipe needs only downloaded bytes, reconstruction
can proceed without locating another stock installation. Creating a recovery ZIP
still requires a verified complete source.

On local Windows NTFS and ReFS volumes, preparation can hold up to 256 large, unique
inputs read-only during reconstruction. A fresh single-use install can keep these
handles until the coordinator verifies stock under the profile lease. To reuse a
hash, each reader reopens the live path with write and delete sharing denied while
the first handle is still open. The contract, volume, file ID and length must match.
The recipe checks the live paths and streams again at the end. Other inputs are
hashed normally. All handles close before the exclusive files-in-use check or when
a failed or canceled operation releases its stage. No verification survives a restart.

On Linux, a first install hashes stock before downloading packs. A retry after
rollback or an update from an installed release checks the managed files and
their native permissions. Additional files needed by a portable recipe are
verified separately. For immediate application, a matching live recipe input
can reuse its check if its inode change time predates the scan. A recent, missing
or ambiguous change time triggers another hash. The launcher still validates file
paths, lengths, permissions and UnityFS bounds, then checks every closed output.
The coordinator hashes the live originals again under the profile lease before accepting the
stage. Overlay files, other source folders and standalone preparation retain their
own checks. The engine verifies the current generation again before publication.

Windows and fresh portable installs on Linux copy only the files modified by the
embedded patch. Linux can reuse the original game the same way after a first-install
rollback. The launcher checks the recorded permissions and requires a complete match
to one storefront's files and directories. The space estimate counts a portable
file that inherits its old permissions as unchanged when its bytes still match.
The recipe reads the verified results from a temporary overlay and reads unchanged
files directly from stock. Cleanup leaves a changed or unrecognized overlay in place.
The backup can read the same stock tree concurrently.
When a Linux repair or update needs original files, the launcher tries the
profile's recovery ZIP first. It then prefers a verified, independent stock
folder selected for that profile over extracting another profile's archive.
The launcher reads unchanged inputs directly from this folder and patches only
private copies. The donor keeps its original permissions.
Preflight includes both patch inputs and outputs, release packs, the stage and
the installation transaction. Separate volumes are checked independently.
For a Windows or Linux repair, the launcher can read just the required recipe
inputs, storefront executable and patch inputs from a separate stock folder.
Windows can also read those inputs from an archive. A missing required file
or directory rules out that donor. An unrelated missing file is harmless for
repair and still rules out using the folder for backup or restoration.
Creating a stock ZIP and restoring the game still require complete verified stock.
Once a launcher-owned stage is reconstructed, the selected downloads and verified
baseline cache files can be discarded. A subsequent retry may download them again. Unrecognized files,
unrelated downloads and the configured recovery ZIP are preserved.

Before uninstall, the coordinator copies the old installation to a unique sibling
directory on the game volume and verifies its contents, including uninstall.zip and
boot.config. Player mod and script directories stay in place through uninstall
and move intact during rollback, so their contents need no extra space. On a
handled failure it reconciles any pending transaction before restoring the copy.
A committed release or unresolved transaction prevents automatic replacement.
Files differing from the restored tree stay in a separate directory named in the log.
A snapshot authorizes removal of each original once. The existing ZIP validation
pass records entry hashes for clearing extracted files and restoring parked settings.
Before removing the ZIP itself, the launcher checks its bytes against the original
snapshot. If a different file appears at an old name, rollback preserves it separately.
On failure the coordinator restores its independent snapshot without retrying the
uninstall from a potentially changed archive.
A process or power loss may leave the sibling copy for manual recovery.

## Clearing and reinstalling the game

Ordinary interruptions use the transaction journal. If the game folder was cleared
and downloaded again, the launcher can release an obsolete catalog after checking
every original file against the recorded storefront manifest. It also checks for
remaining Redux additions, transaction markers and backup evidence. A storefront
verification that leaves Redux additions in place does not qualify.

After saving the cleared version and boot settings, the launcher archives the previous
head as `<guid>-reinstalled.json`. The normal install command can then start from
the freshly verified stock game. Explicit CLI recovery reports `Released` when
that command released the old record.

If the first installation rolled back without a ZIP, an ordinary retry keeps its
record of shared directories. After a clean download, missing shared paths can
instead trigger the same verified handoff. Removing or moving another profile
does not prevent a verified reinstall. When that changes a protected path, the
launcher leaves the interrupted transaction's files in place.

For a Windows first install with backup off, this handoff also checks the old plan,
ownership and both private inventories. The journal must have a complete prepared,
mutating or committed record and no conflicting recovery or retirement state.
It can remove verified temporary payloads before the next space check. It keeps
the metadata, unrelated files and any conflicting payloads. Only the handoff
that just archived the old record may do this. An interruption during cleanup
can leave temporary files behind. Other installations keep their recovery data.

This procedure does not clear the game folder or restore files a player deleted.
Move mods, scripts and personal files out of the installation before clearing it.

On Windows a full KSP2 download from Steam can refill an empty managed folder.
The launcher reserves the profile, checks the depot layout against the original
file names and sizes, and creates only new files. The old record stays in place
until the original files pass verification. A partial restore or a pinned depot
download cannot use this path. Move a partial replacement out of the folder before
restarting through the launcher, or finish it in the original store. A configured
folder that starts empty still requires create-only writes after the Steam lookup.
Profiles with a released catalog keep this protection. Ordinary Steam downloads
can resume an existing partial download.

During a partial redownload, an unmarked folder must match a known generation before
recovery can create a persistent installation lock or startup can write Redux boot
settings. Finishing the storefront download and retrying is enough. The launcher
keeps the old catalog until the stock checks and settings save succeed. If the
transaction has neither an active marker nor a work directory before and after
locking, recovery can reuse the initial check to record an unstarted rollback.

Complete canonical archives remain
eligible for adoption. See [the backup contract](FullSourceInstallationService.Backup.md).
The trusted stock contract includes StreamingAssets and empty directories. boot.config is in no contract.

## Authority, storage and bounds

The only recovery identities are entries already configured in `LauncherConfig`.
Linux Steam detection and legacy profile migration resolve Steam's own `~/.steam/steam` and
`~/.steam/root` links when the app manifest and executable agree. This preserves the profile
identity and leaves links inside the library subject to the usual path checks. Profiles with
existing coordinator storage or an active transaction retain their configured paths.
Roots must be canonical local paths and match their configured executable. Duplicate or
overlapping configured roots fail. Serialized roots never redirect recovery. No active
marker, journal or engine `plan.json` is consulted to discover installation authority.

The canonical catalog paths are:

- `<launcher storage>/full-source-v1/<installation GUID>/installation.json`
- `<launcher storage>/full-source-v1/<installation GUID>/<transaction GUID>.json`
- `<installation parent>/.redux-fullsource-<installation GUID>/<transaction GUID>-source`
- `<installation parent>/.redux-fullsource-<installation GUID>/<transaction GUID>-work`
- `<installation>/uninstall.zip`

The head persists the exact original stock contract, published owned tree and release
identity, archive reference, configured root/identity, ownership exclusions, retention
policy and pending transaction ID. The operation persists exact observed current and
target contracts, authenticated release contract, archive
reference, source/work locations, protected roots, transaction ID and plan digest.
The ready operation is saved before `Apply`. The original stock identity and archive
reference remain immutable across generations.

Version 1 uses canonical System.Text.Json bytes in a digest envelope. Unknown fields,
versions, duplicate properties, noncanonical bytes, bad digests, invalid ownership paths,
root aliases and changed evidence are rejected and retained. Each envelope is bounded
to 96 MiB, with the Common manifest/plan limits still applying. Base64 envelopes add
metadata overhead, so a plan near Common's maximum can hit the catalog limit first.
There is no unbounded in-memory operation history. At most 1024 protected roots are
accepted. New Windows GUID siblings do not accumulate a slot for every retained
transaction directory. Retirement never recursively deletes unknown storage.

The same transaction path validator enforces native Windows path identity, aliases,
reparse points and named streams on catalog and stage paths. `ValidateControlledPath`
is the narrow new Common API for that purpose. `StockArchive.PublishFile` is now public
so durable catalog publication uses the existing same-volume native no-copy rename.
New paths require absence. Replacements recheck the exact prior catalog bytes immediately
before publication. A conflicting head or operation file is not overwritten.

A nontruncating exclusive coordinator lease covers preparation, engine calls, recovery,
publication and launcher-managed startup. It excludes other coordinator instances for
the same configured ID and launcher storage. The engine additionally takes its installation
lease. On Windows and Linux, GUI and CLI launch acquire the coordinator lease before the native or Steam
handoff, including before a catalog exists, and hold it until the intended game is detected,
the handoff fails, waiting is cancelled or the existing startup timeout expires. Native
Windows direct startup uses 30 seconds, Steam and legacy Wine use 120 seconds. A game-session
exit wait does not retain the lease. Unrelated configured roots have independent leases.
Hosts without a full-source adapter can still launch legacy installations without a catalog.

Owned-file verification is synchronous and accepts the caller's cancellation token.
GUI launch performs lease acquisition on a worker task, keeps its existing Cancel action
available during verification, then resumes on the UI context before process handoff.
CLI launch passes its existing interrupt token directly. Both check cancellation again
inside the acquired lease before dispatch. A cancelled verification disposes the lease
and does not start a process. Once handed off, the existing startup timeout, process
detection, cancellation and game-session behavior still apply. The file-stream coordinator
lease can be released on the resumed caller thread.

Cancellation is checked before reservation, during the existing one-MiB digest loop and
before returning the lease. A synchronous filesystem read and any already-required pending
transaction recovery retain their existing completion boundaries. Ordinary marked
installations keep the existing metadata checks. An unmarked folder may require
the additional redownload checks described above.

Apply, explicit repair and uninstall enforce the precondition inside the production
coordinator under that lease. They use the existing game process service to check the
configured intended Windows executable, and the existing file-lock service to probe all
installation files, including mods and uninstall staging folders that legacy operations
skip. Identifiable unrelated games do not block this root. Inaccessible game process
identity or failed process discovery rejects mutation rather than assuming safety. The
game is never force-stopped. Checks run before original archive, operation or catalog
publication, and again after preparation before beginning a generation. Pending reconciliation
checks the same precondition before recovery can roll back files or publish catalog state.
Rejection retains installation, original archive, unknown files and prior recovery evidence.
The empty coordinator lock may be created to establish exclusion, but is never truncated.

Launch lease acquisition verifies the current published ownership manifest after reconciliation
and before returning the reservation. It reuses the generation verifier's controlled paths,
file lengths and SHA-256 hashes. Changed, missing, unreadable or unsafe owned paths fail through
the existing launch failure handling. Explicit repair remains a separate requested operation.
The already read catalog is reused on the healthy path. Only pending recovery rereads the
published catalog, so a repair rollback is checked against the desired published ownership.

The content check runs once per healthy launch reservation. Verification reads only manifest-owned files
and checks expected directories, with no recursive game scan or stock archive payload read.
There is no trusted content cache. Timestamps cannot replace the expected hashes. Large owned
generations still add IO latency before handoff. The GUI remains responsive during that work
and can cancel it through the lease API's caller token.

Healthy catalog inspection, published identity and reconciliation with no pending operation
do not run mutation preconditions and remain usable while the game runs. Startup reports
blocked pending recovery and preserves it for a later retry. Inspecting a catalog or a
transaction marker alone never authorizes rollback.

The reservation closes the launcher's own readiness-check/handoff gap for consumers using
this configured coordinator. File-use probes are observations, not retained handles on every
installation file. They do not sandbox Steam, external tools, another launcher configuration
with different storage, a legacy operation already in progress or user-started games. A late
Steam/game start after timeout or cancellation can still race an external writer. Source input
writers also remain an external exclusion requirement, with exact hash checks detecting changed
input. No broader polling or automatic process termination is introduced.

## Durable sequence and restart

1. Authenticate and verify prepared input. Persist initial stock/ownership authority
   when needed. Reject current edits and unowned collisions before beginning a plan.
2. Persist the preparing operation, then the head's pending ID before creating archive
   or source-stage bytes. Unreferenced operation files cannot have called the engine.
3. When retention is enabled, verify and reuse the existing archive or create one
   against the original contract. Record its SHA-256 and length. With retention off,
   the operation records that the archive was omitted.
4. Transfer and verify the prepared files under a new owned source root. A sparse
   stage contains only the needed changes. Persist the ready operation with its
   backup policy and complete plan digest before calling `Apply`.
5. Save the verified engine result, then atomically publish ownership and release
   identity. Configuration version/channel fields are a retryable UI projection of
   the durable catalog. The installed identity can be read without facade assembly
   reflection. A future selected channel preference remains distinct from installed
   version metadata.

Startup reconciles all configured roots through `Ksp2InstallService`. Launch and install
guards reconcile the actual configured root. They inspect the catalog even when the
engine has already cleared its marker. Early self-update stages, which lack the DI
coordinator, read bounded catalog intent only as a protection signal and block pending
or corrupt metadata without authorizing any recovery.

Preparing-only records verify the old observed generation, retain all stage/candidate
evidence and publish rollback. A created complete archive can be verified against the
persisted stock contract and retained even if its reference had not yet been published.
Ready and terminal operations call `RecoverWithArchiveHealth` with the independently
persisted plan. A complete committed engine record publishes the new generation.
Rollback preserves prior managed ownership and identity. Archive failure is reported
separately after that generation has been published, and blocks subsequent apply or
stock restoration. It never replaces the archive or hides a committed outcome.

Catalog candidates are written with `CreateNew`, flushed to disk, and published by
native rename. Unpublished candidates remain as evidence and never supply authority.
Terminal plans, journals, operation contracts and retirement receipts remain. Published
Windows transactions retire only exact disposable source and engine payloads under the
storage contract. No unknown storage is recursively deleted. Durable directory metadata and storage
controller power-loss ordering remain filesystem-dependent, as in the Common engine.
Tests simulate process interruption, not hardware power cuts.

## Operations and ownership

GUI callers supply `InstallPlan.FullSourceTarget`, its configured installation ID,
optional original stock preparation and the explicit repair flag. Such a plan cannot
contain legacy steps. Full-source uninstall and plain revert plans route to the same
coordinator. Settings' direct uninstall does so too. CLI entry points are:

```powershell
redux-launcher-cli full-source apply <release-id> --channel <channel> --install <configured-id>
redux-launcher-cli full-source repair <release-id> --channel <channel> --install <configured-id>
redux-launcher-cli full-source recover --install <configured-id>
redux-launcher-cli full-source uninstall --install <configured-id> --yes
redux-launcher-cli uninstall --install <configured-id> --yes
```

Apply, update, downgrade and channel switching share the target-generation operation.
Uninstall restores and verifies the original stock generation. The coordinator moves
the pinned stock ZIP beside the game and retires its active catalog last, so the folder
can launch stock or accept a legacy patch. The same profile, root and stock contract
reuse that ZIP and the verified directory exclusions on the next full-source install.
Selecting a legacy stable or snapshot release downloads its stock-based patch chain first, restores stock, then runs the legacy installer. When the Omni ZIP is absent, the launcher verifies a matching stock folder or offers to download one through Steam. The launcher checks space for the legacy uninstall snapshot before removing Omni. The legacy prepatch then creates that snapshot. If the switch stops after stock restoration, select the same release again to finish.

If the process stops after moving the ZIP, `full-source recover` can complete the handoff.

Ordinary update rejects changed or absent owned files. Explicit repair observes bytes
only at previously owned paths, supplies those actual bytes for verified undo, and
omits absent owned files from the actual-current contract. Unknown disk paths never
become managed ownership. On repair rollback the known desired ownership stays old,
while the engine restores the independently observed damaged state. That state still
needs repair. An unchanged old release identity is not a claim that damage disappeared.

Retained unowned files are excluded from published ownership even when target hashes
match. Their exclusions and preexisting unowned directory policy survive later plans.
Previously owned directories that remain because unknown children prevented empty
removal are carried forward as explicit unowned directory exclusions. This permits
later stock restoration without adopting or deleting the unknown children.

`KSP2_x64_Data/boot.config` is outside the coordinator. Parsing a contract drops its
entry, so no hash, file-set check, recipe, stage, backup, journal or catalog covers it,
and any boot.config or none matches stock. `BootConfigSettingsService` edits the file by
key after an install, update or repair, when the graphics jobs option changes and before
each launch. It writes the release's settings from the release descriptor plus the
launcher's own, which win. Release keys overwrite the player's own edits of those keys on
every apply. `build-guid` is never managed.

The release's settings are also published in the catalog (`ReleaseBootConfig`), from the operation
(`BootConfigSettings`) that committed the generation, so they survive a stop between the commit and
the launcher configuration write. The coordinator applies these settings with the installation lock
held during startup, preference changes and launch. When the published generation has no settings
record, the launcher clears any cached settings from another generation and applies its graphics jobs
preference. Installations with unresolved recovery evidence keep their current boot.config.

The step records each key's stock state on the installation the first time it manages the
key, including keys that already hold the wanted value. A stock file has exactly
`wait-for-native-debugger=0`, `hdr-display-enabled=0`, `gc-max-time-slice=3` and a
`build-guid`, so those three keys are recorded with those values and every other key as
absent. The file's current content is not the original, because an earlier build may have
written to it. The record is saved before the file is written. If it cannot be saved, the
file is left alone until the next try. A key that a release drops is written back to its
stock state, and leaves the record only after that write worked. Uninstall puts every
recorded key back and clears the record. Full-source uninstall reads valid settings from the verified
stock archive's legacy boot.config entry before the engine runs. The committed stock generation
records them in `StockBootConfigRestore` so a restart can replay the restore. The archived values
take precedence over the install profile's undo record. A readable legacy entry also establishes
which known Redux boot keys were absent in stock so restoration can remove them. The coordinator clears the pending restore
after the file is restored and any profile undo record is cleared. Changing an
installation's folder clears the record. The step checks no hash and never fails for file content. It reads at most 64 KiB, skips a larger
file with a log line, and replaces the file from a temporary file in its folder that it flushes first, so an
interrupted write leaves the old content. Before a write it deletes the leftover `boot.config.<32 hex digits>.tmp`
files of earlier interrupted writes in that folder, and nothing else. A revert that failed at uninstall keeps its record, and the launcher tries it again
at every start for an installation that is no longer Redux.

Data written before boot.config left the contracts is read without that entry:

- A catalog whose Stock or Ownership lists it is rewritten once in canonical form on its
  first read, after all other checks passed. A release is named everywhere by the digest of its
  normalized contract (`GetNormalizedTargetManifestSha256` on the descriptor), which is what the
  feed plan, the prepared target and the installed identity carry, so an installation and the
  feed agree on a release published in either form. The identity also retains the original published
  digest when different, so update recipes advertised with either digest can use the installed files.
  The catalog's normalized release digest comes from the ownership contract when it is the full release
  contract, or from an operation that committed the recorded release. A later rolled-back operation
  does not replace that release. Migration retries if its committed record is temporarily unavailable.
  Source pins of the original backup that name boot.config are dropped, and so is its journal pin
  when boot.config was the only file recovered through that journal.
- An operation of an earlier build that is still pending is recovered only when it stopped
  while preparing, or while ready before the engine started, with no engine marker or work folder
  (that build wrote ready before entering the engine, which creates the marker first): the game
  folder is verified against the normalized current contract and the existing preparation-only
  reconciliation publishes RolledBack. A ready operation skips the plan digest check, because that
  digest covers contracts listing boot.config, and a game folder that fails verification keeps the
  refusal below. The operation file stays as evidence, and the head is replaced only when its bytes are
  still those the operation was bound to. Once the engine ran, its own journal of that
  operation lists boot.config, so this build cannot recover it. Every action then fails with a
  message that names the way out: restore the original game files (uninstall the game in Steam or
  Epic and delete what is left of the game folder, or replace the portable copy), delete the engine
  marker `.redux-transaction.active` in the game folder if it is still there, delete the
  `.redux-fullsource-<id>` storage folder beside the game folder and the launcher's catalog folder,
  then install Redux again. The message says saves are not affected and carries the real paths. The
  marker is named because a storefront reinstall can leave it, and it blocks every action by itself.
  Nothing is changed on the way. The launcher's startup self-update check shows this message once
  instead of failing startup, and the launch button shows it again.
- A retained terminal operation that lists it is left alone. Payload retirement compares exact
  saved plan bytes, so that operation keeps its payloads.
- An `uninstall.zip` that holds boot.config verifies with that entry ignored, when its embedded
  manifest is the older form of exactly the expected contract. The separate stock settings
  restore checks the archived boot file against its embedded hash before reading it.
- Caches under `baselines` and `prepatch-backups` that an earlier build named by the digest of
  a contract listing boot.config are proven by that name and the boot.config they hold, or by the
  older embedded manifest of an archive. When one holds exactly the bytes of the current
  contract it is renamed to the current name before anything needs space to rebuild it. Otherwise
  it is renamed into `trash` in the preparation cache and deleted from there once the cache of
  the same contract verified. Every preparation first finishes the deletions an earlier run left in
  `trash`. A tree or archive that fails its check stays where it is. Nothing outside `baselines`,
  `prepatch-backups` and `trash` is touched. The caches of the original stock are reclaimed when
  that original is next needed, not before.
- A release published in the older form can supply settings from the authenticated boot.config
  payload in its recipe. The prepared target retains only the small verified bytes as evidence
  for the settings. No boot file is staged or owned by the transaction. Older artifacts may list
  boot.config as a source. The reader drops it and remaps the remaining source indices, and
  refuses a game file recipe that still needs bytes from it. A source contract or update digest
  may name either form. The pinned prepatch bytes are published unchanged and read without
  boot.config, preserving `PrepatchManifestSha256` and the names derived from it.

Journals keep their retired boot derivation fields so older ones still read.

## Parent disposable validation

Run from `ksp2redux.tools`, with no game or editor control:

```powershell
dotnet test tests/Ksp2Redux.Tools.Launcher.Tests/Ksp2Redux.Tools.Launcher.Tests.csproj --no-restore --filter FullyQualifiedName~NativeContainedIntegration --logger "trx;LogFileName=parent-contained.trx" --results-directory "../Library/Omnipatching/fullsource-coordinator/test-results" --verbosity normal

dotnet test tests/Ksp2Redux.Tools.Launcher.Tests/Ksp2Redux.Tools.Launcher.Tests.csproj --no-restore --filter FullyQualifiedName~FullSourceInstallationServiceTest --logger "trx;LogFileName=parent-coordinator.trx" --results-directory "../Library/Omnipatching/fullsource-coordinator/test-results" --verbosity minimal
```

The native integration creates and retains small real Windows stock/release-two/
release-three inputs, exact manifests, `inputs.json`, catalog, stages, original archive
and terminal engine evidence under the Unity checkout's ignored
`Library/Omnipatching/fullsource-coordinator/native-<GUID>/`. The TRX attaches its exact
input location. It runs apply, update/channel change, rejected ordinary drift, explicit
repair/downgrade and uninstall. No main installation or 33 GB archive is used.
The release provider is an independently pinned test authority, not a production
authentication claim. CLI apply with default DI now requires supported schema-three metadata
from its configured online authority and a complete supported baseline.

Live-use evidence is under the checkout's ignored
`Library/Omnipatching/fullsource-live-use/`. The before-guard run executes real coordinator
and CLI entry points with injected process use and real mock-filesystem file handles.
It records seven causal failures and one healthy read-only pass before the guards exist.
The original source snapshots and SHA-256 manifest are retained there. No production file
was replaced with an unfixed copy to obtain those failures.

The focused regressions use actual coordinator apply/uninstall/reconcile, shared GUI
install-plan, Settings uninstall, startup load, CLI full-source, CLI Steam and GUI native
launch paths. Process handoffs/detection are mocked, so no game, Steam or Wine is started
and no process is stopped. Tests check same-root startup/install exclusion, unrelated-root
progress, held managed files/archive, no authority/evidence loss on rejection, healthy
read-only use, interruption rollback and normal apply/recovery. The existing native contained
tests check small disposable Windows filesystem publication and retain their late-arriving
file-reader rollback coverage. They do not validate native game process discovery or launch.

Parent-only contained integration commands from `ksp2redux.tools`:

```powershell
dotnet test tests/Ksp2Redux.Tools.Launcher.Tests/Ksp2Redux.Tools.Launcher.Tests.csproj --no-restore --filter FullyQualifiedName~NativeContainedIntegration --logger "trx;LogFileName=parent-live-use-contained.trx" --results-directory "../Library/Omnipatching/fullsource-live-use/test-results" --verbosity minimal

dotnet test tests/Ksp2Redux.Tools.Launcher.Tests/Ksp2Redux.Tools.Launcher.Tests.csproj --no-restore --filter FullyQualifiedName~LiveUse --logger "trx;LogFileName=parent-live-use.trx" --results-directory "../Library/Omnipatching/fullsource-live-use/test-results" --verbosity minimal
```

## Remaining cutover work

Configured online release preparation and recipe/pack fetching are now implemented.
Independent storefront/offline authentication, whole-game publication, POSIX native transaction, durable directory flush,
mount/metadata policy and genuine Linux/macOS launcher-host validation remain required.
New full-source operations explicitly reject unsupported hosts. Catalog-free legacy
launch on macOS keeps its existing Wine support.

New Windows operations use changed-only source/engine staging and retire verified
terminal payloads. Preparation-cache retention, peak stock-restoration staging,
representative full-game lifecycle disk/time measurements, cancellation latency/resource
tuning and unsupported legacy source/ownership gaps remain work. Provable Windows
existing-backup adoption follows the linked backup contract.
There is no automatic retirement or migration between configured installation identities
or roots. Full asset/source reconstruction, game startup, save/mod generation cutover and
Unity/gameplay fidelity validation are separate remaining gates. No full-game installation,
Unity compilation or gameplay success is claimed by these standalone tests.

The coordinator has real state shared by independent GUI/CLI/startup consumers. Its
catalog/operation/envelope records are distinct persisted shapes. Release/preparation/status
records are the shared public contract, and the unavailable provider supplies the explicit
production dependency boundary. These are the concrete reasons for the new types.
