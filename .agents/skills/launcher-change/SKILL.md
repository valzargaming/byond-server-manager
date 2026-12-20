---
name: launcher-change
description: Change the Civ13 launcher or server-management library safely - where things live, the version bump in two files, host compatibility rules, mirroring into Civ13 while it keeps a copy, and the local checks that match CI. Use for any change under tools/.
---

# Changing the launcher or manager

## Where things live

| Path | What |
| --- | --- |
| `tools/opendream-client/native/` | Windows launcher (C#, .NET 8): `Program.cs`, `LocalHosting.cs` (host.json), `HostSettings.cs` (group configs), `Updater.cs`, `Gui/`, `WebPanel/` |
| `tools/opendream-client/native/tests/` | Launcher tests and `test_release.py` |
| `tools/opendream-client/*.ps1` | Older script launcher and its tests |
| `tools/server-management/` | Manager library (`Core`, `Manager`), `Manager.Tests`, transfer contract docs |
| `tools/byond/version.json` | BYOND pin embedded in the launcher (copy of Civ13's) |

## Rules

- A change that ships in the executable bumps the version in BOTH
  `tools/opendream-client/native/version.json` and
  `tools/opendream-client/native/Civ13.Launcher.csproj` (`<Version>`); CI
  rejects a mismatch. Use the next minor for features, the next patch for fixes.
- A BYOND re-pin (`tools/byond/version.json`) is a change that ships in the
  executable: the launcher embeds the pin at build time, so installed launchers
  keep the old pin until a new release. Copy Civ13/Civ13's file byte for byte,
  bump the patch version, and hand the maintainer release steps
  (`launcher-release`). The `BYOND pin` workflow (`tools/byond/check_pin.py`)
  fails a pin that differs from Civ13 master or changes without a version bump,
  and runs daily to catch a server re-pin not followed here yet.
- Keep host compatibility (AGENTS.md): `%LOCALAPPDATA%\Civ13`, `host.json`
  schema 1 and host script paths from `host.json` stay as they are, or the
  change carries an automatic migration and a test.
- Read a flag or count that a world wrote with the existing `Flag`/`Count`
  helpers in `LocalHosting.cs`; DM writes TRUE as 1 and counts may be floats.
  Write group configs through `HostSettings.WriteGroup`.
- Long host scripts run through `LocalHosting.RunStreamed` with a time limit
  and a Cancel button, never a bare `Process.Start`.
- Every region-board problem gets a plain "Next:" step and fix buttons in
  `BoardAdvice` (`HostBoard.cs`).
- Window layout and visual changes are an art and UI job; keep to existing
  controls and patterns otherwise.
- While Civ13/Civ13 still has `tools/opendream-client/` and
  `tools/server-management/`, open a matching Civ13 PR with the same change.

## Checks

Install the .NET 8 SDK (in a Linux cloud session:
`curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0 --install-dir /tmp/dotnet`).

| Touched | Run |
| --- | --- |
| Anything | `git ls-files -z '*.json' \| xargs -0 -n1 python3 -m json.tool > /dev/null` and the Python syntax check from `repository-checks.yml` |
| Manager library | `dotnet run --project tools/server-management/Manager.Tests` |
| BYOND pin | `python3 -m unittest tools/byond/test_check_pin.py` and `python3 tools/byond/check_pin.py --servers --base origin/main` |
| Release script | `python3 -m unittest discover -s tools/opendream-client/native/tests -p test_release.py -v` |
| Launcher (Windows) | `./tools/opendream-client/native/Build.ps1 -Dotnet <dotnet> -Python <python>`, then `dotnet run --project tools/opendream-client/native/tests/Launcher.Tests.csproj -- tools/opendream-client/native/publish/Civ13.exe <version>` |
| PowerShell scripts | `tools/opendream-client/Test-Launcher.ps1` and `Test-LauncherUpdate.ps1` |

The Windows-only steps run in the `Native Windows launcher` workflow when you
cannot run them; say so in the PR. A green build is not a check of the live
host: note what was not tried on a real host.
