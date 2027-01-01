# KSP2 Redux Updater
This is the installer, updater and uninstaller application for KSP2 Redux.

## Original game backup

The first time a build offers an optional backup, the launcher asks **Keep a
backup of the original game files?** Select either option to see how much free
space the installation needs on each drive. A new profile starts with **Skip
the backup** selected. The launcher remembers your choice for that profile
when the installation succeeds. You can change it later in **Settings → Install Profile**.

A backup lets the launcher restore the original game offline. If you skip it,
some repairs and downgrades may need a clean copy of KSP2 from the same store.
To set the preference in the CLI, use `redux-launcher-cli installs set Testing
--keep-stock-backup on` or `off`, replacing `Testing` with the profile name.
CLI installs use the profile setting without asking.

Older profiles can have a backup without a recorded choice. Before the first
update or repair that would remove it, the launcher asks **Keep your existing
game backup?** Keeping it is selected by default. Choosing removal frees the
space only when the installation succeeds. An unattended update keeps an
existing backup until you choose in the launcher or set the preference in
the CLI.

Keep the launcher up to date even when installing an older game build.
Launcher 0.6.5.3 cannot read the installation record created without a backup.

## Interrupted upgrades

Before replacing an older installation, the launcher saves and checks a
temporary recovery copy next to the game. If the upgrade stops unexpectedly,
open the launcher again. Choose **Yes** to verify and restore the previous
installation. The launcher keeps the interrupted files separately and shows
their location. Choose **No** to leave the folders alone and decide next time.
Other profiles remain available.

Leave the recovery folder in place until the operation finishes. This copy
is separate from the optional original game backup. If the new installation
already succeeded, the launcher keeps that version.

## macOS

The launcher supports Apple Silicon Macs running macOS 14 or later. Download
`Ksp2Redux-macos-arm64.dmg` from the [launcher releases](https://github.com/KSP2Redux/Updater/releases).
It includes Wine and DXMT to run the Windows game with Rosetta. You can download your
own Windows copy of KSP2 from Steam in the launcher. For Omni builds, select a game
folder you own on an APFS volume and use its actual path. Linked folders and files
with unsupported ownership or permissions can prevent a safe install.

The app uses an ad hoc signature. If macOS asks for approval, first check that you
trust the download. Follow [Apple’s instructions for opening an unverified app](https://support.apple.com/guide/mac-help/open-a-mac-app-from-an-unknown-developer-mh40616/mac).

1. Open the `.dmg` and drag **KSP2 Redux** into **Applications**.
2. Open KSP2 Redux. When macOS says it could not verify the app, click **Done**.
3. Open **System Settings**, go to **Privacy & Security**, and scroll down to **Security**. Next to
   the message about KSP2 Redux, click **Open Anyway**, then confirm with your password or Touch ID.
4. Click **Open Anyway** once more when macOS asks. From then on the launcher opens normally, until
   you download a new version.

The launcher checks for updates and opens the new disk image download. Quit the
launcher and replace the whole app in Applications. This also updates the bundled CLI.

Wine is the default. If a build includes a compatible `KSP2.app` and Mac game data,
you can enable **Launch natively** in Settings for that profile. A Windows-only
snapshot still needs Wine. If you switch back to one, turn off **Launch natively**
to resume playing through Wine.

The native player and Wine have separate saves and backups. Switching keeps both
sets in place. **Open Game Data Folder** and save backups follow the selected mode.
The native game normally uses `~/Library/Application Support/com.Intercept-Games.Kerbal-Space-Program-2`.
If `~/Library/Application Support/Intercept Games/Kerbal Space Program 2` already exists,
Unity uses that Editor folder instead. The launcher leaves both folders in place.

## Command line

`redux-launcher-cli` drives the same install path as the launcher window, from a terminal. It reads
and writes the same configuration, so the two stay in step. Commands that change that configuration, such
as `installs add` or `settings set`, ask you to close the launcher window first, because the window
would overwrite the change when it next saves.
Commands such as `current`, `installs show` and `doctor --offline` can inspect profiles
while the window is open. They leave configuration migrations and pending installation
recovery to the launcher or a command with exclusive access.

For a direct launch, `redux-launcher-cli launch --wait` waits for the game to
exit and reports its exit code. The launcher window can open once startup is
detected or after a maximum startup wait of two minutes. Steam runs the game
itself, so a Steam launch returns after startup or timeout, even with `--wait`.

Install it with one line. Nothing needs administrator rights.

```powershell
irm https://raw.githubusercontent.com/KSP2Redux/Updater/main/scripts/install-cli.ps1 | iex
```

```sh
curl -fsSL https://raw.githubusercontent.com/KSP2Redux/Updater/main/scripts/install-cli.sh | bash
```

That drops the binary in `%LOCALAPPDATA%\Programs\redux-launcher-cli` or `~/.local/bin` and puts it
on your PATH. On a Mac the same `curl` line installs the Apple Silicon build, and the macOS launcher
app also carries a copy at `KSP2 Redux.app/Contents/MacOS/redux-launcher-cli`. Running it again
upgrades in place. Then:

```sh
redux-launcher-cli --help              # every command, with examples
redux-launcher-cli detect              # find KSP2 the way the launcher does
redux-launcher-cli installs add        # add the install it found to the config
redux-launcher-cli update              # install the newest build in its channel
redux-launcher-cli launch              # start the game
```

No KSP2 on this machine, or on a Mac, where Steam will not download it? The CLI can fetch your own
copy with your Steam account, no Steam client needed:

```sh
redux-launcher-cli steam login         # scan a QR code with the Steam Mobile App, or --password
redux-launcher-cli steam download      # download KSP2 into ~/Games and add it as the active profile
redux-launcher-cli update              # then install Redux into it
```

The sign-in is shared with the launcher window. On macOS, `launch` uses the same
profile and saves as the launcher window. For Windows builds it uses the launcher’s
Wine runtime, or CrossOver if Wine is unavailable. `kill` stops the game.
To check native availability or change the mode for a profile named Testing, use

```sh
redux-launcher-cli installs show Testing
redux-launcher-cli installs set Testing --native-launch on
redux-launcher-cli installs set Testing --native-launch off
```

Everything in the launcher's Settings tab is here too. Each install profile carries its own launch
settings: `installs show` lists them, `installs set` changes them (including launching through Steam
on Windows and Linux), and `installs delete` removes a copy of the game from disk along with its
profile. `settings` shows and changes the patch source, concurrent chunks and verbose logging,
`open install|logs|game-data|storage` opens those folders, and `news` lists the latest posts.

Use `version --check` to check for an update. The CLI also reports new releases once
a day in a terminal, unless you pass `--no-update-check`. For the standalone CLI,
`self-update` installs the newest build and `self-uninstall` removes the binary,
leaving your launcher config alone. The CLI inside the Mac app updates with the app
and cannot be removed separately.

For scripting, `--json` puts a document on stdout and everything else on stderr, exit codes are
stable, and `completion pwsh|bash` prints a shell completion script.

### Switching between snapshots on Windows, Linux and Apple Silicon Macs

On Home, choose the snapshot channel and select the build you want. The list includes
older patches and newer Omni builds. Use `update` for the latest release, or choose an
older build explicitly. For example, while 26w43a is still listed, you can preview
and then install it with these commands.

```sh
redux-launcher-cli list --channel snapshot
redux-launcher-cli install 106488 --channel snapshot --dry-run
redux-launcher-cli install 106488 --channel snapshot
```

Close the game first. Keep the original game backup if you plan to switch back.
For a downgrade from Omni the launcher verifies that it can restore the original
game before downloading the patches. It restores the game and applies the older
release once the patches are ready. If the backup is missing or disabled, you may
need an unmodified copy from the same store. Point the launcher at a separate game
folder when prompted. In the CLI, use the profile name or ID from `installs show`
and the folder containing the original `KSP2_x64.exe`, then retry the install.

```sh
redux-launcher-cli installs set Testing --stock-source "/path/to/original/Kerbal Space Program 2"
redux-launcher-cli install 106488 --channel snapshot --install Testing
```

The launcher keeps your settings and mods. Older builds may be incompatible with
newer saves and mods, so keep a separate copy of saves you want to use again.
If installation stops after restoring the original game, fix the reported problem
and choose the desired release again.

When you switch back to a legacy build, the launcher can move the Omni stock
backup outside the game folder for reuse. A later Omni install with backups off
can still have that separate archive on disk. Settings diagnostics and
`redux-launcher-cli doctor --offline` distinguish it from an active backup.
Leave recovery files in place while a restore is pending.

If a legacy restore was interrupted while the game executable was missing, keep
`uninstall.zip` and `UninstallTemp` in place. Select that profile and use **Uninstall
Redux** in Settings or `redux-launcher-cli uninstall`. The launcher verifies the
folder and backup before it resumes the restore. Once the original game is back,
choose the snapshot again.

## Development

Requires the .NET 11 SDK (pinned in `global.json`).

```sh
dotnet build          # build everything
dotnet test           # run the test suite
```

When packaging a manual preview, pass the full version to both the launcher and CLI
publish commands, for example `-p:Version=0.6.5.4-preview.9`. Use the same version
in the macOS package workflow. The SDK adds the commit to the informational
version. For a source archive without Git metadata, also pass
`-p:SourceRevisionId=<full commit hash>`. Keep the shared version in
`Directory.Build.props` unchanged until the next stable release. The automatic
updater compares numeric versions only. To reach users of the 0.6.5.4 previews,
the next stable launcher must be 0.6.5.5 or newer.

Each channel has one release feed that lists every build it offers, legacy patches and
Omni builds together. The public feeds are `manifest-beta.json` and `manifest-stable.json`
on both mirrors. An Omni entry is a short `omni` reference to `descriptor.json`, which is
hosted beside the release's packs and holds its complete file lists. The entry pins the
size and SHA-256 of that file. The launcher reads it only for the build being installed
or repaired, and always rechecks the build against a fresh copy of the feed.

The first Omni build raises a feed to schema 4. Stable launcher 0.6.5.3 cannot read that
schema and must be updated before it can list or install builds from the channel, older
ones included. Release stable launcher 0.6.5.5 or newer before publishing an Omni build
to either public channel.
A new launcher still reads schema 3 feeds, where the file lists were inside the feed. The
uploader moves those lists to each entry's own GitHub release the next time it publishes.
Keep the referenced releases available for that migration. Update all writers of a
shared internal feed before switching it to schema 4, even if its name ends in `.v3.json`.
A version can have several legacy patch routes or one Omni entry. Retrying the same
Omni release preserves its original date after the descriptor and destinations match.

Before the first Omni build on a public channel, its feed must exist and every legacy
patch in it must use hosted chunks. The uploader refuses to continue otherwise, and also
when another release already uses the version or the snapshot label. A public Beta
feed keeps the newest five versions, legacy and Omni builds counted together. After each
Beta publish the uploader deletes the R2 files of versions that left the feed, including
older ones that an interrupted cleanup left behind. Stable files are never deleted.

For Windows full-source releases, the uploader's `prepare-full-source` command accepts an
optional `updateSources` array in its publication options. Each entry has a `root` for
the frozen prior player and a `manifest` for the canonical target contract published
with that player. Both paths are relative to the options file or absolute. The uploader
publishes a separate recipe for each prior target. An updated launcher fetches that
recipe directly when the configured installation's published contract and files match. Fresh
installs, repair, and unsupported generations use the stock recipe.
The Windows launcher compresses newly created stock backups and checks every
decompressed file against the stock contract before publishing the archive.
For a pristine install it can read the original game directly while preparing
the release and backup, saving a separate stock cache copy.
When preparation uses an existing backup, the launcher verifies complete stock
coverage and caches only the original files referenced by the selected recipe.
Windows repair and updates without a direct recipe keep installed files that
already match the authenticated target. The launcher downloads only packs needed
by the remaining files and rechecks the retained files under the installation lock.
Migration with a verified existing stock backup can also retain authenticated
owned files. When the owned installation already matches the complete published
target, migration adopts it without downloading or staging player files.
Windows uninstall stages changed stock files directly from the verified backup.
Redux-only files are moved into transaction storage and serve as their own undo
until commit. New stock files release their temporary stage as each file is published.
Feed-selected Windows installs and updates can move an exact private preparation
stage into transaction storage when both locations are on the same volume.
The native transaction still checks each staged file and keeps its rollback data.
The write stays within its staging budget, and an existing backup stays in
place if creation fails.

On an Apple Silicon Mac, run `packaging/macos/build-mac-app.sh --no-dmg` to
build the app and CLI. See the [Mac runtime guide](packaging/macos/runtime-layout.md)
for adding Wine and DXMT. To build just the launcher app, use

```sh
dotnet msbuild src/Ksp2Redux.Tools.Launcher/Ksp2Redux.Tools.Launcher.csproj \
  -t:BundleApp -p:RuntimeIdentifier=osx-arm64 -p:Configuration=Release \
  -p:SelfContained=true -p:PublishSingleFile=false
```

The solution (`Ksp2Redux.Tools.slnx`) is laid out as:

| Path | What it is |
|---|---|
| `src/Ksp2Redux.Tools.Launcher` | The Avalonia launcher/updater app (the main deliverable) |
| `src/Ksp2Redux.Tools.Cli` | Headless CLI over the launcher's install path (`redux-launcher-cli`) |
| `src/Ksp2Redux.Tools.Common` | Shared patch engine (`Patching/`) and release-feed schema (`Models/`) |
| `src/Ksp2Redux.Tools.GameCli` | Developer CLI and MCP server that drives the Redux Unity editor and the running game (`ksp2redux-cli`). Not part of a release, the game repo builds it with `scripts/build-cli.ps1` |
| `src/Ksp2Redux.Tools.Installer` | Windows WPF installer |
| `src/Ksp2Redux.Tools.PatchApplier` / `PatchGenerator` | CLI tools to apply/create patch files |
| `src/Ksp2Redux.Tools.Uploader` | CLI tool that publishes releases and the manifest |
| `tests/` | NUnit test suite (incl. Avalonia headless UI tests) and the MockGame fixture |
| `design/` | The `@ksp2redux/design` web design system, previews, and conventions |

Package versions are managed centrally in `Directory.Packages.props`; shared
MSBuild settings (including the version) live in `Directory.Build.props`.
Warnings are errors.

## Releasing

Bump `<Version>` in `Directory.Build.props` and merge to `main`. CI detects
the new version, tags `updater-v<version>`, and publishes one release holding
both products (see `.github/workflows/release.yaml`):

| Asset | What it is |
|---|---|
| `Ksp2Redux-win-x64.exe`, `Ksp2Redux-linux-x64` | the launcher |
| `Ksp2Redux-macos-arm64.dmg` | the macOS launcher, with the Wine runtime and the CLI inside |
| `redux-cli-x64.exe`, `redux-cli-x64`, `redux-cli-macos-arm64` | the command line tool |

The CLI asset names must never contain `win` or `linux`. The launcher's
self-update picks its download out of this same asset list with
`Assets.FirstOrDefault(a => a.Name.Contains("win" or "linux"))`, and launchers
already installed cannot be fixed, so an asset that matched would be handed to
them as an update to themselves. Note `windows` contains `win`, and so does
`darwin`, so the rule is about the substring. A test in `CliReleaseServiceTest` holds the CLI to it.

The release notes lead with a table saying which file is which, because a
single page with four binaries on it is how people end up downloading the
command line tool when they wanted the launcher.

Publishing to winget is a separate manual step, see `packaging/winget`.

Please report problems with the launcher in
[Issues](https://github.com/KSP2Redux/Updater/issues) or in the [KSP2 Redux Discord server](https://discord.gg/uAAf7dHjn4).

## KSP2 Redux
For more information about KSP2 Redux, see [our website](https://ksp2redux.org) or the [Redux GitHub page](https://github.com/KSP2Redux/Redux).

## Contact
You can contact us in the [KSP2 Redux Discord server](https://discord.gg/uAAf7dHjn4).
