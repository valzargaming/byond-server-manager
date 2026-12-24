# Moving hosts from the Civ13 launcher to this repository

This repository holds the same launcher code that Civ13/Civ13 shipped (imported
at Civ13 `2aa8296a`). A host's existing setup keeps working without any change,
because nothing the launcher reads depends on where its source code lives.

## What stays the same

| Setting | Where it lives | Changed by the move |
| --- | --- | --- |
| Launcher data (`host.json`, settings, phone panel settings and devices, status requests) | `%LOCALAPPDATA%\Civ13` (or the root passed on the command line) | No. The folder name is kept on purpose. |
| Manager journal | the group's state folder (for example `D:\Civ13Regions\earth\manager\journal.jsonl`) | No. |
| `host.json` | schema 1, absolute paths (optional `"mesh"` ignored by launchers before 2.23) | No. Same parser (`tools/launcher/native/LocalHosting.cs`). |
| Mesh node state (`ipc.json`, `ipc-token`) | `%LOCALAPPDATA%\Civ13\mesh` (new subfolder, only when `"mesh"` is enabled) | No existing file moves or changes. |
| Host scripts | the Civ13 checkout named by `control.script` (for example `D:\GitHub\Civ13\scripts\gaia-host\gaia_host.py`), with `scripts/shard-group`, `scripts/windows/host` and `tools/transfer_storage` beside it | No. The scripts stay in Civ13/Civ13; the launcher calls them by absolute path. |
| Group configs (`earth.json`, `tdm.json`) and region folders | wherever the host keeps them | No. The launcher only passes their paths to the host scripts. |
| Installed `Civ13.exe` | the install folder | No. Same file name and version line. |

Rules that keep this true. Any change that breaks one of them must ship with an
automatic migration and a test for it:

- Never rename `%LOCALAPPDATA%\Civ13` or move files out of it.
- Never change `host.json` without accepting schema 1 as it is today.
- Never look for host scripts relative to the launcher's own folder; always use
  the paths in `host.json`.
- Civ13/Civ13 keeps `scripts/gaia-host`, `scripts/shard-group`,
  `scripts/windows/host` and `tools/transfer_storage` while any launcher calls them.

## Updates for installed launchers

Launchers up to 1.5.65 only take updates from the channel file on Civ13/Civ13's
`native-launcher-updates` branch and only download from
`https://github.com/Civ13/Civ13/releases/download/`. From 1.5.67 the launcher
(`native/Updater.cs`) reads the channel on both repositories' `native-launcher-updates`
branches, trusts release URLs under either repository's `/releases/download/`, and
installs the newer valid release of the two. A channel that is missing or broken is
skipped, so neither home can stop updates on its own. The switch is automatic:

1. **Bridge release 1.5.67, published from Civ13/Civ13 as today** (Civ13 PR with the
   same `Updater.cs` change). Every installed launcher picks it up through the existing
   Civ13 channel, with no action on the host.
2. **Later releases are published from this repository, starting at 2.0.0**
   (`launcher-v2.0.0`). Its release workflow and
   `release.py` now publish here (`launcher-v<version>` tags, channel on this
   repository's `native-launcher-updates` branch).
3. For launchers that missed the bridge, also point Civ13's channel at the newest
   release until every host is on 1.5.67 or later. Civ13's channel only trusts Civ13
   release URLs on old launchers, so that means publishing the same EXE as a Civ13
   release too. After the last host updates, Civ13's channel can stay where it is.

No step touches `%LOCALAPPDATA%\Civ13`, `host.json` or the Civ13 checkout.

## Checking a host after an update

From the launcher: Host server tab, Status. It must show the same group,
regions and ports as before. From a terminal:
`py -3 <Civ13 checkout>\scripts\shard-group\shard_group.py --config <group.json> status`.
