# Unreleased launcher changes

* Speeds up Omni installs, upgrades, and downgrades on Windows with faster backup checks and transaction staging. The launcher and CLI request high CPU performance during installs and restore the prior Windows power policy afterward.
* Shows progress during stock preparation, reconstruction, verification, and cleanup. The launcher waits for committed cleanup before closing.
* Moves Repair game files to Settings → Install Profile and offers it on Home when managed-file verification finds damage. Repair uses the installed release and tells you if that build is unavailable.
