# Unreleased launcher changes

* Lists Omni builds alongside previous snapshots on Windows and Linux. Choose an older snapshot on Home to go back. If a mirror is out of date, the launcher keeps your installed Omni build selected.
* Checks the selected release and available disk space before removing an older snapshot. Keeps current settings, including a deliberate reset, across upgrades and recovery.
* Preserves Linux directory permissions when upgrading and repairing. Recognizes Steam installations reached through Steam's standard Linux links.
* Lets you replace an invalid recovery folder and tells you which original edition you need. Fixes retries after an interrupted backup or stock restore.
* Speeds up Omni installs, upgrades, and downgrades on Windows with faster backup checks and transaction staging. The launcher and CLI request high CPU performance during installs and restore the prior Windows power policy afterward.
* Shows progress during stock preparation, reconstruction, verification, and cleanup. The launcher waits for committed cleanup before closing.
* Moves Repair game files to Settings → Install Profile and offers it on Home when managed-file verification finds damage. Repair uses the installed release and tells you if that build is unavailable.
