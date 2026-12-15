# Moving hosts from the Civ13 launcher to this repository

This repository holds the same launcher code that Civ13/Civ13 shipped (imported
at Civ13 `2aa8296a`). A host's existing setup keeps working without any change,
because nothing the launcher reads depends on where its source code lives.

## What stays the same

| Setting | Where it lives | Changed by the move |
| --- | --- | --- |
| Launcher data (`host.json`, settings, phone panel settings and devices, status requests) | `%LOCALAPPDATA%\Civ13` (or the root passed on the command line) | No. The folder name is kept on purpose. |
| Manager journal | the group's state folder (for example `D:\Civ13Regions\earth\manager\journal.jsonl`) | No. |
| `host.json` | schema 1, absolute paths | No. Same parser (`tools/opendream-client/native/LocalHosting.cs`). |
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

Installed launchers (1.5.x) only take updates from the channel file on
Civ13/Civ13's `native-launcher-updates` branch and only download from
`https://github.com/Civ13/Civ13/releases/download/` (`native/Updater.cs`). The
release workflows here still check for `Civ13/Civ13`, so nothing is published
from this repository by accident. The switch is automatic for every host:

1. **Bridge release, published from Civ13/Civ13 as today.** Built from this
   repository's code, it trusts both release locations and reads the channel
   file from both, preferring this repository's.
2. Every installed launcher picks up the bridge release through the existing
   Civ13 channel, with no action on the host.
3. **Later releases** are published from this repository only. Civ13's channel
   file keeps pointing at the newest release for launchers that skipped the
   bridge.

No step touches `%LOCALAPPDATA%\Civ13`, `host.json` or the Civ13 checkout.

## Checking a host after an update

From the launcher: Host server tab, Status. It must show the same group,
regions and ports as before. From a terminal:
`py -3 <Civ13 checkout>\scripts\shard-group\shard_group.py --config <group.json> status`.
