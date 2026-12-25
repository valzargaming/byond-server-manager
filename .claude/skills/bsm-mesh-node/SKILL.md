---
name: bsm-mesh-node
description: Work safely on BYOND Server Manager's Rigmesh sidecar (tools/mesh-node), RM01 IPC and R3 network ops, MeshWanPanelBridge, StorageBackedSharedGroup placement rules, opt-in translation and view-render delegation hooks, PHP 8.6 pin alignment, and offline or loopback verification. Use for any change touching tools/mesh-node/, tools/server-management/Mesh/, tools/php/version.json, MeshWanPanelBridge.cs, or mesh delegation hooks.
---

# BSM mesh node and Rigmesh integration

This skill covers BYOND Server Manager's opt-in [rigmesh](https://github.com/Valgorithms/rigmesh) sidecar and its C# launcher and manager integration. [AGENTS.md](../../../AGENTS.md) and [launcher-change](../launcher-change/SKILL.md) still apply in full.

## Key files

| Path | What |
| --- | --- |
| `tools/mesh-node/bin/bsm-mesh` | CLI entry point: `serve --state <dir> [--listen 127.0.0.1:PORT] [--network-listen HOST:PORT] [--tunnel-listen HOST:PORT] [--tunnel-ports CSV]` and `doctor` |
| `tools/mesh-node/src/MeshApp.php` | Registers BSM IPC ops, R3 network ops, persistent peer state, queues, and R6 tunnel reconciliation |
| `tools/mesh-node/tests/MeshAppTest.php` | PHPUnit tests for `MeshApp` |
| `tools/mesh-node/composer.json` | Requires PHP `^8.6`, `ext-sodium`, and `valgorithms/rigmesh: dev-master` |
| `tools/php/version.json` | Pinned official Windows PHP zip manifest (`win-x64`, `8.6.1`, SHA-256 verified), aligned with `Valgorithms/rigmesh-env (^8.6)` |
| `tools/server-management/Mesh/MeshControlClient.cs` | Typed C# client over `IMeshClient` for `bsm.*` ops and delegation helpers |
| `tools/server-management/Mesh/MeshPhpInstaller.cs` | Validates and installs the pinned PHP zip embedded from `tools/php/version.json` |
| `tools/server-management/Mesh/RegionPlacement.cs` | Deterministic multi-host placement advisor (`RegionPlacement`) and move runbook planner (`RegionMovePlanner`) |
| `tools/launcher/native/LocalMesh.cs` | Sidecar launch/stop, PHP selection, tunnel planning, and live `FetchHostMetricsAsync` wiring |
| `tools/launcher/native/MeshCommand.cs` | Cross-OS `--mesh` CLI for status, doctor, peers, tunnels, placement, move-plan, pairing (`--public-key`), revoke, and estop |
| `tools/launcher/native/MeshServeCommand.cs` | Cross-OS `--mesh-serve` worker polling `bsm.next` via `DynamicMeshClient` and enforcing `MeshActionPolicy` |
| `tools/launcher/native/ManagerWiring.cs` | Wires the launcher's in-process manager loop and `DynamicMeshClient` into `MeshHostRunner` |
| `tools/launcher/native/HostBoard.cs` | Region board parsing and `BoardAdvice` plain-language next steps and fix buttons |
| `tools/launcher/native/MeshWanPanelBridge.cs` | WAN operator panel bridge over RM01 without custom CA certs |
| `tools/launcher/native/Gui/MeshPage.cs` | Mesh tab overview displaying `MeshWanPanelBridge` status, tunnel plan, and placement preview |
| `tools/launcher/native/LocalTranslator.cs` | Opt-in translation delegation hook (`ai.translate` then `edge.translate`) with local Edge fallback |
| `tools/launcher/native/ViewRender/ViewRenderer.cs` | Opt-in view-render delegation hook (`render.view`) with local Node 22 `byond-devtools` fallback |
| `tools/launcher/native/ViewRender/RenderService.cs` | Loopback HTTP render service accepting an optional `meshRender` delegate before falling back to `renderer.Render` |

## Runtime and compatibility defaults

- `host.json` stays at schema 1 (`"mesh"` is optional: `enabled`, `root`, optional `php`). When `enabled` is `false`, the launcher never starts the sidecar.
- Networking defaults to off (`SharePolicy::localOnly()`). No peer listener opens unless `--network-listen` or `--tunnel-listen` is explicitly passed.
- The IPC listener (`IpcService`) and all `TunnelClient` forwards bind strictly to `127.0.0.1` (ports `1024..65535`).
- `bsm-mesh` never starts or stops game servers directly; remote actions are scope-checked and queued for the owning launcher's `bsm.next` worker.
- `ipc.json` and `ipc-token` are deleted on clean shutdown, and `Node::onStop()` closes all tunnels and cancels pending timers and deferreds.
- `tools/php/version.json` pins Windows PHP `8.6.1` (`win-x64`) with `"ecosystem_baseline": "Valgorithms/rigmesh-env (^8.6)"`, matching `tools/mesh-node/composer.json` (`"php": "^8.6"`, `"ext-sodium": "*"`). Note that `tools/mesh-node` depends on `Valgorithms/rigmesh` R1 (`registerIpcOp`, `IpcService`), R3 (`registerNetworkOp`), and R6 (`TunnelServer`/`TunnelClient`) on `master`.

## IPC and R3 operations (`src/MeshApp.php`)

Built-in rigmesh ops (`status`, `inventory`, `metrics`, `doctor`, `shutdown`) remain available over the same authenticated loopback IPC connection.

### Core and operator ops (IPC and R3)

| Op | IPC behavior | R3 network scope | Guardrails and notes |
| --- | --- | --- | --- |
| `bsm.hello` | Returns sanitized node info (`schema: bsm.mesh.v1`, `version: 0.1.0`, `peer_id`, `os_env`, `php_version`, `network_exposed`, optional `network_address` / `tunnel_address`) | `observe` | Never exposes tokens or secrets |
| `bsm.metrics` | Returns local or remote (`peer`, or `peer_id` fallback with `peer` precedence) host headroom telemetry (`host_id`, `peer_id`, `online`, `free_cores`, `logical_cores`, `cpu_utilization_pct`, `thermal_celsius`, `battery_pct`, `free_memory_mb`, `total_memory_mb`, `free_disk_mb`, `used_ports`, `features`, `os_env`, `provenance`) | `observe` | `free_cores` stays `null` unless genuinely measured (never substitutes `logical_cores`); placement fails closed to `unknown` |
| `bsm.panel.snapshot` | Returns WAN operator panel snapshot (`schema: bsm.panel.v1`, `host_id`, `peer_id`, `regions`, `host_metrics`, `wan_ready`, `tunnels_active`, `provenance`); local IPC may pass sanitized `regions` to update cache | `observe` | Emits both `run` and `state` on sanitized regions; network callers are strictly read-only and cannot mutate cached panel state |
| `bsm.panel.action` | Validates `region_id` and `action` (`start`, `stop`, `restart`, `wake` only; `wake` maps to `thaw`) and queues `shard_group` action for `bsm.next` (or forwards when `peer` or `peer_id` is set) | `lifecycle` | Rejects `args`, `script`, `command`, `cmd`, `flags`, `argv`, and `shell`; `MeshActionPolicy` requires `confirmed: true` (strict boolean) and `receipt_id` matching `^[A-Za-z0-9._-]{8,64}$` for `stop`, `restart`, `freeze` (and `clear-travel-hold` under `control`) |
| `bsm.storage.sync` | Plans or syncs confined storage scopes (`records`, `front_door`, `savestream`, `builds`) and directions (`plan`, `push`, `pull`) | `control` | Enforces `save_complete.txt` by default on `savestream`; rejects traversal, absolute paths, backslashes, and symlinks; falls back to local SHA-256 chunk planning when no external sync handler is wired |
| `bsm.delegate` | Routes allowlisted sidecar ops (`ai.translate`, `edge.translate`, `render.view`, `audio.tts_synthesize`) to a configured local handler or capable trusted peer | `control` | Rejects `command`, `cmd`, `shell`, `argv`, `script`, `flags`, `path`, `cwd`, and `env`; fails fast with `no_capable_peer: true` when unavailable; inbound R3 never re-forwards |
| `bsm.build.delegate` | Allowlisted remote DM build delegation (`project`, `target`, optional `peer`, `artifacts_scope: "builds"` only) backed by Rigmesh `JobManager` when attached (or in-memory `$queuedBuildJobs` fallback otherwise) | `control` | Rejects `args`, `script`, `command`, `cmd`, `flags`, `argv`, `shell`, `path`, `cwd`, and `env` |
| `bsm.build.status` | Returns sanitized build job status (`job_id`, optional `peer`): `{ ok, job_id, project, target, state, artifacts_scope, updated_at_unix, error_summary?, provenance }` | `observe` | Strict `job_id` validation (`^[A-Za-z0-9._-]{1,64}$`, no `..`); rejects unknown IDs with `ok: false`; only inspects `artifacts_scope: "builds"` jobs |
| `bsm.build.logs` | Returns bounded sanitized build job log tail (`job_id`, optional `limit` clamped `1..200`, optional `peer`): `{ ok, job_id, state, lines, truncated }` | `observe` | Strict `job_id` validation; strips control chars, sanitizes via `PrivacySanitizer`, caps line bytes |
| `bsm.build.cancel` | Idempotently cancels a non-terminal build job (`job_id`, optional `peer`): `{ ok, job_id, state, canceled }` | `control` | Strict `job_id` validation; rejects unknown IDs with `ok: false`; terminal jobs return `canceled: false` |

### Additional registered IPC ops

- `bsm.peers` - lists non-revoked peers from `TrustStore` with granted scopes, `connected` status, optional `last_seen_unix`, and saved endpoint metadata.
- `bsm.pair.begin` / `bsm.pair.accept` - single-use, TTL-bounded (`30..3600` s, default `300` s) pairing token flow persisting trust and peer endpoints via `PersistentNodeState`.
- `bsm.revoke` - revokes a peer, persists trust, closes any tunnels targeting that peer, and purges pending queued actions and `pendingInvokes` for that peer.
- `bsm.estop` - calls `Node::panicKill()`, closes all tunnels, marks and clears `pendingOffers`, and clears or fails pending `bsm.next` and `bsm.invoke` queues; also registered as an R3 network op requiring `lifecycle` scope, `confirmed: true` (strict boolean), and `receipt_id` matching `^[A-Za-z0-9._-]{8,64}$`.
- `bsm.next` / `bsm.reply` - long-poll queue for the launcher's `MeshActionWorker`.
- `bsm.invoke` - outbound IPC forwarding via `TcpTransportClient` and inbound R3 network op whose required scope is resolved dynamically by `MeshApp::resolveInvokeScope` (`shard_group`, `gaia_host`, `transfer_agent` only; rejects forbidden flags including `--config`, `--store`, `--peer-store`, `--peer-url`, `--peer-token-file`, `--root`, `--force`, `--skip-countdown`, and `--unsaved`). Inbound R3 uses the peer's granted `TrustStore` scopes.
- `bsm.tunnels` - lists or reconciles (`action: "sync"`) loopback-only `TunnelClient` forwards (`game`, `transfer`, `doorman`, `relay_control`, bind `127.0.0.1` only, ports `1024..65535`).

## `MeshWanPanelBridge` (zero custom CA certs)

`tools/launcher/native/MeshWanPanelBridge.cs` bridges launcher hosting state, allowlisted operator actions, and pairing invites over Rigmesh RM01:

- `RequiresCustomCa` is always `false`: zero custom CA certificate (`ca.cer`) install is required and there is no home Wi-Fi subnet restriction.
- `PublishSnapshotAsync` projects `RegionCard` items into sanitized `MeshPanelRegionSummary` records (dropping invalid IDs or IDs containing `..`) and sends `bsm.panel.snapshot`.
- `InvokeActionAsync` forwards allowlisted `start`, `stop`, `restart`, or `wake` actions via `bsm.panel.action`.
- `CreatePairingInviteAsync` calls `bsm.pair.begin` with default scopes `observe` and `lifecycle` (default TTL `300` seconds).
- `ReadStatusAsync` reads `bsm.panel.snapshot` for `Gui/MeshPage.cs` and falls back to `Offline()` on I/O, timeout, socket, or invalid-data errors.
- Legacy `tools/launcher/native/WebPanel/` stays untouched as an opt-in fallback.

## `StorageBackedSharedGroup` in `RegionPlacement.cs`

- `RegionDemand` defines `bool StorageBackedSharedGroup = false`.
- `RegionPlacement.Evaluate` keeps co-located regions in the same `SharedFileGroup` pinned (`does_not_benefit`) unless BOTH the region and the co-located peer region set `StorageBackedSharedGroup = true`.
- `OperatorApprovalRequired` is always `true` on every `PlacementProposal` and `RegionMovePlan`. Placement and move plans are advisory only; no automatic moves or failover happen here.
- `LocalMesh.FetchHostMetricsAsync` populates host metrics via `bsm.metrics` while preserving host identity, `IsPrimary`, and `HasRelay` from topology so peers cannot spoof them. Live `free_cores`, `cpu_utilization_pct`, `thermal_celsius`, and `battery_pct` flow from Rigmesh `HostMetrics` through `bsm.metrics` and `MeshControlClient.ParseHostMetrics` into `MeshHostMetrics` (optional trailing nullable fields) and `RegionPlacement.Plan`. Unmeasured `free_cores`, `free_memory_mb`, `free_disk_mb`, or `players` stay `null` and produce `unknown` (stay put).

## Opt-in sidecar delegation hooks

Both hooks are disabled when their delegate is `null` and fall back cleanly to existing local behavior on error, timeout, or invalid reply:

- **`LocalTranslator`** (`tools/launcher/native/LocalTranslator.cs`):
  - `CreateMeshTranslator(MeshControlClient)` wraps `TranslateViaMesh`, which tries `ai.translate` (`ai_router`, then `ollama`) and falls back to `edge.translate` (`edge_translator`).
  - `TryTranslateViaMeshAsync` enforces a bounded timeout (`DefaultMeshTranslateTimeout = 5s`), rejects blank text or text over `MaxTranslateTextChars` (`2000`), validates reply length, and returns `null` when unavailable, invalid, or timed out so callers fall back to the local Edge translator.
- **`ViewRenderer` and `RenderService`** (`tools/launcher/native/ViewRender/ViewRenderer.cs`, `RenderService.cs`):
  - `ViewRenderer.CreateMeshRenderDelegate(MeshControlClient)` wraps `RenderViewViaMesh`, which sends raw dump bytes over `bsm.delegate` (`render.view`, required feature `node22_devtools`, max dump `8 MB`, max PNG `16 MB`, timeout `15s`).
  - `ViewRenderer.TryRenderViaMeshAsync` checks `IsValidPng` (PNG magic bytes and size cap) and returns `null` on failure, timeout, or bad PNG bytes so callers fall back to local Node 22 `byond-devtools`.
  - `RenderService` accepts an optional `meshRender` delegate: `Handle` tries `ViewRenderer.TryRenderViaMeshAsync` on `POST /render` before calling `renderer.Render(...)`, and `StartFor` passes `meshRender` into `ViewRenderer` as well.

## Protocol pitfalls

- **`bsm.next` timeout field:** `MeshActionWorker` must send `timeout_ms` (matching `MeshApp.php`). `MeshApp.php` also accepts `wait_ms` as a rolling-upgrade fallback, so keep both in mind during cross-version checks.
- **`bsm.pair.accept` key and token consumption:** `bsm.pair.accept` requires `public_key_b64` (a base64-encoded 32-byte Ed25519 public key) in `MeshControlClient.PairAccept`, `MeshCommand --public-key`, and `MeshPage`. Failed or expired offers are recorded in `$consumedTokens` so retries cannot bypass expiry or scope checks.
- **`TcpTransportClient` `'error'` key on `bsm.build.delegate`:** Rigmesh `TcpTransportClient` rejects frames carrying an `'error'` key and drops `job_id`. On failed remote `bsm.build.delegate` responses with `job_id`, `buildDelegateNetwork()` replaces `'error'` with `'error_summary'` and returns `status: "failed"`, and `buildDelegateIpc()` maps `'error_summary'` back to `'error'`.
- **Server-generated `request_id`:** `bsm.invoke` and `bsm.panel.action` always generate `request_id` server-side and ignore caller-supplied values to prevent cross-peer hijack.
- **Timeout ceiling alignment:** `MeshApp::MAX_INVOKE_TIMEOUT_MS` and `MeshActionPolicy.MaxInvokeTimeoutMs` are both `1_800_000` ms (`Limits.Long`) so `MeshHostRunner` and `MeshApp.php` never prematurely clamp `Limits.Start` (600 s) or `Limits.Long` (1800 s).

## Offline and loopback verification

Run only the checks relevant to what changed, and label every result honestly as `measured`, `simulated`, or `untested` (offline or loopback runs do not prove live-host behavior).

### Repository checks (`.github/workflows/repository-checks.yml`)

```bash
git ls-files -z '*.json' | xargs -0 -r -n1 python3 -m json.tool --no-ensure-ascii > /dev/null
git ls-files -z '*.py' | xargs -0 -r python3 -c 'import sys, ast; [ast.parse(open(p, encoding="utf-8").read(), p) for p in sys.argv[1:]]'
```

### .NET offline tests

On Ubuntu 24.04 Linux, pass `-p:UseAppHost=false` to `dotnet restore` and `dotnet run`:

```bash
dotnet restore tools/server-management/Mesh.Tests/Mesh.Tests.csproj --configfile tools/server-management/NuGet.Config -p:NuGetAudit=false --disable-parallel -p:UseAppHost=false
dotnet run --project tools/server-management/Mesh.Tests/Mesh.Tests.csproj --no-restore --configuration Release --disable-build-servers -p:UseSharedCompilation=false -p:UseAppHost=false
python3 -m unittest discover -s tools/launcher/native/tests -p test_release.py -v
```

`Launcher.Tests` and `SocialContracts` are Windows-only (`Launcher.Tests` runs after publishing `Civ13.exe`, or via the `Native Windows launcher` workflow):

```powershell
./tools/launcher/native/Build.ps1 -Dotnet <dotnet> -Python <python>
dotnet run --project tools/launcher/native/tests/Launcher.Tests.csproj -- tools/launcher/native/publish/Civ13.exe <version>
```

### PHP 8.6 syntax and PHPUnit (`tools/mesh-node`)

```bash
php -l tools/mesh-node/bin/bsm-mesh
php -l tools/mesh-node/src/MeshApp.php
php -l tools/mesh-node/tests/MeshAppTest.php
composer --working-dir=tools/mesh-node install --no-interaction --prefer-dist
composer --working-dir=tools/mesh-node test
php tools/mesh-node/bin/bsm-mesh doctor
```

### C# to PHP loopback E2E

Follow `.github/workflows/mesh-node.yml`: start `bsm-mesh serve --state <tmp-state>`, wait for `<tmp-state>/ipc.json`, then run `Mesh.Tests` with `MESH_E2E_STATE` and `MESH_E2E_SHUTDOWN=1`, confirming clean exit and removal of `ipc.json`:

```bash
STATE=$(mktemp -d)
php tools/mesh-node/bin/bsm-mesh serve --state "$STATE" >"$STATE/stdout.log" 2>"$STATE/stderr.log" &
NODE_PID=$!
# Wait until "$STATE/ipc.json" exists and is non-empty, then:
MESH_E2E_STATE="$STATE" MESH_E2E_SHUTDOWN=1 dotnet run --project tools/server-management/Mesh.Tests/Mesh.Tests.csproj --no-build --configuration Release --disable-build-servers -p:UseSharedCompilation=false
wait "$NODE_PID"
test ! -e "$STATE/ipc.json"
rm -rf "$STATE"
```

## Hygiene and security checklist

- Never commit secrets, tokens, `ipc.json`, `ipc-token`, `identity.json`, `trust.json`, `peers.json`, or host-specific `host.json` files.
- Never commit non-loopback IP addresses (only `127.0.0.1` loopback belongs in IPC, tunnel, and render-service specs), hostnames, private config, or player data.
- Keep `.agents/skills/bsm-mesh-node/SKILL.md` and `.claude/skills/bsm-mesh-node/SKILL.md` byte-identical (verify with `cmp`).
- Use `-` instead of em dashes in all docs and skill files.
