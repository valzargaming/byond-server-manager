# BYOND Server Manager

The Civ13 launcher (player client and host manager) and the server-management
library, moved out of [Civ13/Civ13](https://github.com/Civ13/Civ13) so one
launcher can serve several BYOND games (Civ13 and Pocket Stronghold 13).

Imported from Civ13/Civ13 at commit 2aa8296a814826a7b34c262dc0f2109bcd5ad123.
The earlier history of these files stays in Civ13/Civ13.

| Path | What |
| --- | --- |
| `tools/launcher/` | The launcher (`native/` is the Windows app, plus cross-OS `--manage`, `--web-panel`, `--mesh-serve` and `--mesh`) |
| `tools/mesh-node/` | Local rigmesh sidecar node (`bin/bsm-mesh`, loopback IPC) |
| `tools/server-management/` | Manager library, `Mesh` remote-control core (`IMeshClient`, `MeshConfig`, `MeshControlClient`, `MeshActionPolicy`, `MeshHostRunner`, `MeshActionWorker`, `RegionPlacement`), transfer contract, tests |
| `tools/manager-log-tests/` | Manager log fixture used by the launcher tests |
| `tools/byond/version.json` | BYOND pin embedded in the launcher (copy of Civ13's) |
| `tools/php/version.json` | Pinned portable PHP 8.6+ (`win-x64`) fallback embedded in the launcher for the Mesh node |
| `.github/workflows/` | Launcher build, draft, release, mesh-node and server-management CI |

The host scripts the launcher drives (`scripts/gaia-host`, `scripts/shard-group`)
still live in Civ13/Civ13; the launcher calls them from a Civ13 checkout.

Installed launchers still update from Civ13/Civ13 releases. Until a release that
trusts this repository is out and this repository is public, releases keep being
published from Civ13/Civ13.

Existing hosts keep working unchanged; see [MIGRATION.md](MIGRATION.md) for what
stays the same and how installed launchers move over to updates from here.

## CI

Every pull request (any base branch) and every push to `main` runs these; a new
push to a pull request cancels that pull request's older run. Actions are pinned
to full commit SHAs with the version in a comment.

| Workflow | Runs when | Checks |
| --- | --- | --- |
| Repository checks | always | actionlint on workflows, JSON and Python syntax, PowerShell syntax |
| Native Windows launcher | launcher, Core, Mesh or BYOND pin changes | release controls, single-file build, packaged commands, tab renders, updater replacement, management and social contracts |
| Offline server management contracts | server-management, manager log or management UI changes | contracts, manager playbook tests (`Manager.Tests`), offline `Mesh.Tests`, log projection and presentation, on Linux and Windows |
| Mesh node | mesh-node or Mesh client changes | PHP 8.6 `composer test`, `bsm-mesh doctor`, and C# to PHP loopback E2E on Linux and Windows |
| Offline native social companion | companion or social changes | provider build, injected contracts, companion pipe tests |

Run the manager tests locally with
`dotnet run --project tools/server-management/Manager.Tests` (.NET 8 SDK).
