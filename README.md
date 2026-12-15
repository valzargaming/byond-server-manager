# BYOND Server Manager

The Civ13 launcher (player client and host manager) and the server-management
library, moved out of [Civ13/Civ13](https://github.com/Civ13/Civ13) so one
launcher can serve several BYOND games (Civ13 and Pocket Stronghold 13).

Imported from Civ13/Civ13 at commit 2aa8296a814826a7b34c262dc0f2109bcd5ad123.
The earlier history of these files stays in Civ13/Civ13.

| Path | What |
| --- | --- |
| `tools/opendream-client/` | The launcher (`native/` is the Windows app) |
| `tools/server-management/` | Manager library, transfer contract, tests |
| `tools/manager-log-tests/` | Manager log fixture used by the launcher tests |
| `tools/byond/version.json` | BYOND pin embedded in the launcher (copy of Civ13's) |
| `.github/workflows/` | Launcher build, draft, release and server-management CI |

The host scripts the launcher drives (`scripts/gaia-host`, `scripts/shard-group`)
still live in Civ13/Civ13; the launcher calls them from a Civ13 checkout.

Installed launchers still update from Civ13/Civ13 releases. Until a release that
trusts this repository is out and this repository is public, releases keep being
published from Civ13/Civ13.

Existing hosts keep working unchanged; see [MIGRATION.md](MIGRATION.md) for what
stays the same and how installed launchers move over to updates from here.
