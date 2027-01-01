# Unreleased launcher changes

* Leaves unrelated personal files in place during a full legacy reinstall. Moves conflicting files and obsolete game components into a separate folder beside the game and reports its location.
* Tracks files installed by legacy patches so a rollback or later uninstall removes unchanged patch files and protects player edits.
* Checks the original game backup before undoing bundle conversions. A damaged or incomplete backup now stops the restore with recovery instructions.
* Recovers damaged profiles that contain null install or feed lists without resetting other settings.
* Offers one mirror switch per refresh and avoids guessing the installed release channel while offline.
* Shows the preview number and source revision in Settings, About, the startup log and copied diagnostics.
* Checks that the original game can be restored before downloading a Stable or Snapshot patch to replace an Omni build.
* Lets you choose whether to keep a backup of the original game files before installation. The free space estimate updates as you choose. The launcher remembers your choice for that profile after a successful install.
* Asks before removing an existing original game backup if you never chose a preference. Unattended updates keep it until you decide.
* Leaves pending recovery work and saved settings untouched when you check an installation with the CLI.
* Offers to restore your previous installation on restart if an upgrade from an older build was interrupted.
* Cleans up the temporary working copy immediately when preparation stops or fails, including on Linux and macOS.
* Lets you reopen the launcher after startup while a script using `launch --wait` waits for a directly launched game to exit.
* Keeps Snapshot selected when switching to Stable would install the same or an older early build.
* Offers Repair after a failed game file check when launching with Wine. Retries brief interruptions while checking whether KSP2 is running on macOS.
* Includes the install type, backup status and availability of the original game folder in copied diagnostics. Reports the current selection and the last update attempt separately.
* Explains whether the launcher is applying a direct Omni update, combining several updates or rebuilding from original files.
* Shows progress within large files while rebuilding and verifying the game, and counts files while preparing a rollback.
* Shows the file check between clicking Launch and starting an Omni game. The CLI writes progress to stderr and respects `--quiet`.
* Keeps embedded styles out of Community article previews.
* Recognizes installed Stable builds from 0.2.7.0 through 0.2.8.2 and warns before downgrading between them. Home now shows the published version for these builds.
* Shows both versions when a CLI update would downgrade a non-Omni install and explains how to choose the older build.
* Keeps Windows game output separate from the CLI response. Scripts can read the launch result while the game is running.
* Updates the news renderer to Avalonia.HtmlRenderer 12.1.0, which fixes article styling on systems using the Thai calendar.
* Lists Omni builds alongside previous snapshots on Windows, Linux and Apple Silicon Macs. Choose an older snapshot on Home to go back. If a mirror is out of date, the launcher keeps your installed Omni build selected.
* Tells you on Home when a channel's builds need a newer launcher, instead of saying the list could not be refreshed or asking you to switch mirrors.
* Supports installs, repair and recovery on APFS. Mac players can use Wine or choose **Launch natively** when a build includes a native player. The two modes keep separate saves and backups.
* Updates the CLI bundled with the Mac app as part of the whole app, preserving its signature.
* Checks the selected release and available disk space before removing an older snapshot. Keeps current settings, including a deliberate reset, across upgrades and recovery.
* Preserves Linux directory permissions when upgrading and repairing. Recognizes Steam installations reached through Steam's standard Linux links.
* Lets you replace an invalid recovery folder and tells you which original edition you need. Fixes retries after an interrupted backup or stock restore.
* Speeds up Omni installs, upgrades, and downgrades on Windows with faster backup checks and transaction staging. The launcher and CLI request high CPU performance during installs and restore the prior Windows power policy afterward.
* Builds game files while the rest of the release downloads and reads far less from disk. When the launcher's cache and the game are on different drives, temporary game files go on the game drive.
* Combines compatible Omni updates you skipped into a single installation. When a complete update path is available, you can catch up without the original game files.
* Repairs only the damaged files on Windows and Linux instead of rebuilding the whole game.
* Makes the original-game backup for Omni builds optional and off by default, which saves time and about 19 GB. Turn on **Keep a stock backup for offline restoration** in Settings to create one. Without it, repairing or going back to an older snapshot can need a clean copy of the original game from Steam, Epic or a separate folder. Preview users keep their current setting.
* Recovers from an interrupted install when you replace the game folder with a clean copy of the original game. Rebuilds a damaged download cache and restores the previous snapshot if an upgrade fails.
* Shows progress during stock preparation, reconstruction, verification, and cleanup. The launcher waits for committed cleanup before closing.
* Moves Repair game files to Settings → Install Profile and offers it on Home when managed-file verification finds damage. Repair uses the installed release and tells you if that build is unavailable.
