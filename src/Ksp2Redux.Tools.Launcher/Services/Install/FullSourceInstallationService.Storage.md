# Terminal storage lifecycle

This extends the existing coordinator and transaction engine. It does not scan or
clean arbitrary retained conversion folders. No original installation, preparation
baseline, authoring source or complete `uninstall.zip` is a deletion target.

Windows and Linux source stages can copy only changed owned target files. The
normal Linux launcher uses a separate preparation directory for each operation and
moves an exact verified stage into transaction storage on the same mount. Otherwise
it copies the needed files and discards the verified preparation stage. The engine
moves new file blobs into place and keeps removed originals by rename for rollback.
With a recovery ZIP, stock restoration stages changed files from the verified
archive. Without one, the launcher verifies the selected original installation
and copies its contracted files into a private source. The install, catalog and
operation storage cannot serve as this external source. On Windows, new stock
files can move directly from that copy into the game. Replacements and their
undo files still use separate slots. The external folder is only read, including
during interruption and retry. Existing journals keep their original staging mode.
The operation retains the complete current, target and release contracts throughout.

## Preparation cache

On Windows, when the launcher cache and game are on different drives, an owned stage
goes in `.redux-stages-<installation id>/<stage id>` beside the game. Packs and prepatch
inputs stay in the launcher cache. Each volume is budgeted for its own peak, including
the space for the later game transaction when using a fallback recipe. The cache holds
the stage receipt with the original installation ID and root. Cleanup derives the
permitted sibling from the configured profile and skips disconnected, retargeted,
overlapping or unrecognized stages. Older receipts describe cache-local stages.

Ordinary Windows and Linux installs hold a stage receipt open until apply ends.
When a build stops before handoff, cleanup checks the whole directory layout
against the locked receipt. An unknown entry blocks removal. In a recognized
layout, each file is hashed immediately before deletion. A partial or changed
file stays with its receipt while verified siblings can be reclaimed.
Linux checks the mount identity of the stage and each descendant against the
parent mount. A bind mount blocks cleanup even if its contents are byte-identical.

On the next preparation backed by a fresh authenticated feed, the launcher also checks
older stages that have no receipt. The root and each descendant must be at least
12 hours old by last write time. An authenticated target must match the directory
layout and every present file, including sparse stages. A locked or unfamiliar
stage stays at its original path. A verified stage is moved under a receipt before
deletion so interrupted cleanup can resume. A recovery ZIP has independent authority
and remains outside this migration.

The age, manifest, and receipt rules are shared. Windows uses exclusive file opens
and checks the atomic move. Linux also checks advisory locks and mount identity.
The macOS adapter must provide equivalent controlled-path, lock, and same-volume
rename checks before enabling this cache cleanup with the Omni pipeline.

### Interrupted manifest reads

The authority recheck before apply holds the prepared stage lease. If the
manifest transfer breaks, the launcher retries the GET on the same authority
after 1, 5, 10, 30, 60 and 120 seconds. The install bar shows the next retry
number and seconds remaining, then restores the current phase and count.
Plain CLI output writes one line per wait. Each retry discards the partial body.
Cancellation
interrupts the read or delay. A completed response still has to pass validation
and identify the selected release. A successful retry reuses the live stage and
backup without downloading the packs or rebuilding the files.

A later launcher process cannot resume from a `.stage-v1` receipt. It describes
the tree for cleanup and may describe a sparse stage. It cannot authenticate the
selected release, retained files or observed installed generation.
After the last failed attempt, `ReleasePreparedTargetAsync` discards the
prepared backup and releases the stage for verified cleanup. Skipping that
call alone would still leave the next preparation lease free to sweep the stage.

A cross-run resume would need a separate, bounded reservation before that sweep.
Under the preparation and installation locks it would have to rule out pending
transactions, fetch fresh authority for the same release and profile, recheck
the baseline and retained files, and verify the complete expected stage and
recovery ZIP again. A receipt or cached digest alone cannot authorize apply.
Any stage already handed to a transaction belongs to normal transaction recovery.

## Transaction storage

Retirement runs after successful ownership publication, after pending recovery has
published a healthy terminal outcome, and before the next ordinary apply/uninstall. Healthy
read-only inspection and launch readiness do not initiate retirement. The public
`RetireCompletedPayloadsAsync` API retries it independently. All paths require the
existing exclusive coordinator lease, no pending catalog ID or active engine marker,
the configured game-use checks, and the engine's exclusive installation lease.
The game is never started or stopped.

Explicit repair defers retirement of the preceding operation. It preserves every
remaining prior source, payload and receipt byte while the existing owned-path
observation accepts changed or missing managed files. Ordinary retirement and
ordinary apply still reject that damage. A successfully repaired generation retires
its own terminal payloads normally. The preserved preceding history needs explicit
review after the new head supersedes it.

The head must identify the exact terminal operation and result. Committed ownership
must equal that operation's target with the existing unowned exclusions. Rollback
verifies the actual old observation, including damaged bytes restored by explicit
repair, against its published ownership bounds. The operation's independently saved
plan digest pins the entire canonical engine plan. Only its original exclusion lists
are read from disk, and rebuilding every other field must reproduce all plan bytes.
Original stock identity and the complete stock contract remain fixed. Each operation binds its backup policy. With a retained archive, its reference is published only after complete StockArchive verification. Before deleting transaction payloads, the engine rehashes and holds those ZIP bytes read-only. An archive-free operation uses the verified terminal generation and the same retirement authority. A verified completion record grants no further deletion and avoids
another stock-sized archive scan. Apply/recovery/uninstall retain their existing
independent archive-health checks.

If a private addition changes before the engine starts, during staging or during
Windows direct publication, automatic recovery can continue after verifying the
rolled-back game and terminal journal or the witnessed absence of engine storage.
The conflicting source and transaction evidence stay on disk. Explicit cleanup
still reports the mismatch. A conflict in the game, rollback data or retained
archive still blocks recovery.

After a committed opt-out, readiness and startup cleanup finish removing the pinned
archive before saving retirement authority. A changed ZIP blocks removal. If the
update rolled back, the previous ZIP remains pinned and recovery checks its health.
Older receipts may still include the cleared `BackupToRemove` pin.
Only a valid archive reference can reproduce that field for the exact receipt
comparison. It grants no authority over a file in the game folder.

If the first backup never completed and no release was published, retry and
uninstall can use the live game once it matches the complete original stock
contract. A missing archive from a published release still requires verified
recovery material.

New heads use `retain-contracts-v1`. A legacy `retain-all-v1` head remains readable
and is durably transitioned under the lease before retirement authority is saved.
Pending legacy operations are reconciled with their original bytes before this
transition. An absent `SparseSourceStaging` flag preserves complete-source staging.

## Exact retained and retired data

A clean storefront reinstall can also release verified private files of a
Windows first install interrupted during publication. See
[Clearing and reinstalling the game](FullSourceInstallationService.md#clearing-and-reinstalling-the-game).
This does not publish a commit or rollback result for the abandoned journal.

| Root | Retained | Eligible payload |
| --- | --- | --- |
| Configured installation | All published files, user/unowned data, transaction lock, complete original uninstall.zip | None |
| Launcher full-source-v1/installation-ID | installation.json while managed, released stock receipt after handoff, operation journals, coordinator.lock, retirement receipts and unpublished candidates | None |
| Owned storage beside the game folder | The verified stock archive while the folder is released to stock, keyed by the install root and stock contract | None. A matching full-source install moves the same archive back into the game folder. |
| Owned operation-ID-work | Exact plan.json, original journal and recovery when present, payload-retirement.json and payload-retirement.complete | Only pinned numbered blobs within target, undo, removed and rollback, then those empty directories |
| Owned operation-ID-source | Exact source contract persists in the operation/receipts | Only manifest files and directories, then the empty root |
| Preparation cache | Unused and interrupted preparation evidence | Linux preparation discards the normalized prepatch tree and completed downloads it used after reconstruction. It does this under its own cache lease. |

`operation-ID-retirement.json` saves the published head bytes, operation digest,
plan digest, source manifest and whether engine storage was observed absent after
terminal rollback. `payload-retirement.json` saves the exact source/work inventories
and authorization digest. The completion file contains that inventory's SHA-256.
These are persisted shapes, not new runtime managers or a cleanup framework.

The launcher checks the inventory before deleting anything. On Windows the
first cleanup after a direct install from stock without a ZIP can reuse read
handles for large originals moved into rollback storage. The cleanup job must
independently authorize each slot and check its identity and readable range.
An accepted background job owns the handles until it finishes. Rejected jobs
and failed operations release them. No receipt stores this optimization.

On the first cleanup after a verified Unix commit with an owned stage, it checks names, sizes and modes
of private undo and removed files up front. It verifies their contents once, just
before deleting each file. If a same-size change is found, earlier verified files
may already be gone. The changed file survives and cleanup remains incomplete.
Retries and rollbacks verify the entire remaining inventory before deletion.
Every deletion requires the expected native physical identity, containment and
exact file bytes. Directories are removed nonrecursively.
Unknown entries, changed bytes, named streams, reparse points,
aliases, conflicting journals, new configured installations inside a stage and
unhealthy archives fail while preserving remaining payloads. Native checks use the
existing volume-identity/path validator. No hardlinks are created.

An interruption leaves the durable inventory. Retry permits only already deleted
inventory members to be absent. Unpublished intent and completion records can resume
only exact trusted prefixes. A complete receipt rejects any recreated payload,
including byte-identical files. Cancellation after commit does not undo the published
generation. A later operation uses a new transaction ID, never resumes an intentionally
retired payload. If terminal rollback has no engine storage, independent coordinator
authority witnesses that absence before the engine creates retirement metadata. The
original pinned plan is retained without inventing an engine journal.

Only the transaction bound by the current head can newly acquire terminal retirement
authority. On Windows and Linux, cleanup also checks preparation-only sources,
including sources from earlier attempts. The journal must identify a verified
release or an external restore matching the full stock contract. No pending operation,
active engine marker or work directory for the candidate may exist. Each remaining
entry must match the source contract. A separate
receipt closes this authority before the empty source directory is removed. Unexplained
payloads remain for review. Future ordinary apply/uninstall operations finish eligible
preceding terminal retirement before replacing that head. Explicit repair preserves the
preceding terminal history as described above. Historical
metadata no longer consumes a protected-root slot for every sibling: new source/work
roots are absent canonical GUID siblings, whose physical disjointness is checked by
the existing native validator. Other configured installations and catalog storage
remain protected. Retained sibling directories are never deleted by that change.

## Focused Windows verification

From ksp2redux.tools:

```powershell
pwsh -File scripts/test-full-source-preparation.ps1 `
  -IsolatedBuild `
  -TestFilter 'FullyQualifiedName~StorageLifecycle' `
  -ParentFeedbackPath '..\..\.agents\omnipatching-work\launcher-windows-storage-lifecycle.feedback.md'
```

Supply the actual absolute parent feedback path when using the runner. It preserves
the exact command, source pins, log, TRX and machine-generated summary in a fresh
ignored Library/Omnipatching/launcher-preparation/tests-* directory. Tests use tiny
synthetic roots. Native cases retain their inputs, manifests, catalog, receipts and
results below Library/Omnipatching/fullsource-coordinator/native-*. No retired
fullscale fixture is resumed. Broad unchanged suites and whole-stock copying/hashing
are unnecessary for this lifecycle verification.

This is Windows standalone evidence. It does not establish hardware power-loss
ordering, a hostile-writer sandbox, native game-process discovery, whole-game delivery,
legacy partial-backup migration, Release GUI/CLI distribution, Unity compilation,
gameplay, Linux/macOS behavior or source-player completion.
