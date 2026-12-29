---
name: launcher-change
description: Change the Civ13 launcher or server-management library safely - where things live, the version bump in two files, host compatibility rules, mirroring into Civ13 while it keeps a copy, and the local checks that match CI. Use for any change under tools/.
---

# Changing the launcher or manager

## Where things live

| Path | What |
| --- | --- |
| `tools/launcher/native/` | Windows launcher (C#, .NET 8): `Program.cs`, `LocalHosting.cs` (host.json), `HostSettings.cs` (group configs), `HostBoard.cs` (region board and `BoardAdvice`), `ManagerWiring.cs`, `LocalMesh.cs`, `MeshCommand.cs`, `MeshServeCommand.cs`, `MeshWanPanelBridge.cs`, `LocalTranslator.cs`, `Updater.cs`, `Gui/`, `ViewRender/`, `WebPanel/` |
| `tools/launcher/native/tests/` | Launcher tests (`LocalMeshTests.cs`, `ViewRenderTests.cs`, `WebPanelTests.cs`, `ManagerWiringTests.cs`), `SocialContracts/`, and `test_release.py` |
| `tools/server-management/` | Manager library (`Core`, `Manager`, `Mesh`), `Manager.Tests`, `Mesh.Tests`, transfer contract docs |
| `tools/mesh-node/` | Optional PHP `^8.6` Rigmesh sidecar (`bin/bsm-mesh`, `src/MeshApp.php`, `tests/MeshAppTest.php`, `composer.json`) |
| `tools/byond/version.json` | BYOND pin embedded in the launcher (copy of Civ13's) |
| `tools/php/version.json` | Pinned Windows PHP `8.6.1` zip embedded as `php.json` (`Valgorithms/rigmesh-env` `^8.6` baseline) |

## Rules

- A change that ships in the executable bumps the version in BOTH
  `tools/launcher/native/version.json` and
  `tools/launcher/native/Civ13.Launcher.csproj` (`<Version>`); CI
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
- For Rigmesh sidecar, RM01 op, `MeshWanPanelBridge`, `RegionPlacement`
  (`StorageBackedSharedGroup`), or opt-in delegation changes (`LocalTranslator`,
  `ViewRenderer`, `RenderService`), follow
  [`bsm-mesh-node`](../bsm-mesh-node/SKILL.md): keep networking off by default,
  keep loopback-only binds (`127.0.0.1`), require no custom CA cert or home
  Wi-Fi restriction in `MeshWanPanelBridge` (legacy `WebPanel/` stays opt-in),
  and keep `OperatorApprovalRequired = true` on all placement proposals and
  move plans.
- Window layout and visual changes are an art and UI job; keep to existing
  controls and patterns otherwise.
- Onboarding a new BYOND game hosted through the BYOND server manager requires:
  (1) a static HTTPS BYOND join redirect page in `Civ13/civ13.github.io`
  (`<slug>/index.html`, validated by `tools/test_persistence_join.py`) pointing
  to the game's front-door/gateway `byond://` address,
  (2) a dedicated Discord status channel under `❗ Important ❗` (`#<slug>-0`)
  AND a dedicated Discord category (`<Game Name>` with `#<slug>`, `#ooc-<slug>`,
  `#lobby-<slug>`, `#asay-<slug>`, `#ic-<slug>`), and
  (3) `"play": {"url": "https://..."}` on its `status_channels` / `servers`
  entry in Centurion (`profile.json` / `bot.php`) so the live Discord status
  card displays a **Play** link button.
- While Civ13/Civ13 still has `tools/launcher/` and
  `tools/server-management/`, open a matching Civ13 PR with the same change.

## Checks

Install the .NET 8 SDK (in a Linux cloud session:
`curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0 --install-dir /tmp/dotnet`).
On Ubuntu 24.04 Linux, pass `-p:UseAppHost=false` to `dotnet restore` and
`dotnet run` so .NET does not try to emit a native apphost binary when running
offline test projects.

| Touched | Run |
| --- | --- |
| Anything | `git ls-files -z '*.json' \| xargs -0 -r -n1 python3 -m json.tool --no-ensure-ascii > /dev/null` and the Python syntax check from `repository-checks.yml` |
| Manager library | `dotnet run --project tools/server-management/Manager.Tests -p:UseAppHost=false` |
| Mesh library | `dotnet restore tools/server-management/Mesh.Tests/Mesh.Tests.csproj --configfile tools/server-management/NuGet.Config -p:NuGetAudit=false --disable-parallel -p:UseAppHost=false` and `dotnet run --project tools/server-management/Mesh.Tests/Mesh.Tests.csproj --no-restore --configuration Release --disable-build-servers -p:UseSharedCompilation=false -p:UseAppHost=false` |
| Mesh node (PHP 8.6) | `for f in tools/mesh-node/bin/bsm-mesh tools/mesh-node/src/MeshApp.php tools/mesh-node/tests/MeshAppTest.php; do php -l "$f" \|\| exit 1; done`, plus `composer --working-dir=tools/mesh-node test` and `php tools/mesh-node/bin/bsm-mesh doctor` after `composer install` |
| Mesh E2E (C# to PHP) | Run `Mesh.Tests` with `MESH_E2E_STATE` pointing at a running `bsm-mesh serve --state <dir>` process and `MESH_E2E_SHUTDOWN=1` (see `bsm-mesh-node` and `.github/workflows/mesh-node.yml`) |
| BYOND pin | `python3 -m unittest tools/byond/test_check_pin.py` and `python3 tools/byond/check_pin.py --servers --base origin/main` |
| Release script | `python3 -m unittest discover -s tools/launcher/native/tests -p test_release.py -v` |
| Launcher and SocialContracts (Windows-only) | `./tools/launcher/native/Build.ps1 -Dotnet <dotnet> -Python <python>`, then `dotnet run --project tools/launcher/native/tests/Launcher.Tests.csproj -- tools/launcher/native/publish/Civ13.exe <version>` and `SocialContracts` via the `Native Windows launcher` workflow |

Test matrix split: `Contracts`, `Manager.Tests`, `ManagerLogTests`, `Mesh.Tests`,
`ManagementPresentation`, `CompositionTests`, `FileReaderTests`, and
`RegistrationTests` run cross-platform (pass `-p:UseAppHost=false` on Linux).
`SocialContracts` and `Launcher.Tests` are Windows-only and run in the
`Native Windows launcher` workflow (`windows-latest`); note when you could not
run them locally. A green build is not a check of the live host: note what was
not tried on a real host.
