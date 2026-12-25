# BSM mesh node (`tools/mesh-node`)

`tools/mesh-node` is BYOND Server Manager's local [rigmesh](https://github.com/Valgorithms/rigmesh) sidecar (`bin/bsm-mesh`). The Civ13 launcher starts it when `host.json` enables `"mesh"` and talks to it over loopback RM01 IPC (`127.0.0.1` only).

By default networking stays off (`SharePolicy::localOnly()`): no peer listener is opened unless `--network-listen` or `--tunnel-listen` is explicitly passed. The node never starts or stops game servers directly; remote actions are scope-checked and queued for the owning launcher's `bsm.next` worker.

## Requirements and setup

- PHP `^8.6` with the `sodium` extension (and standard Composer dependencies such as `zip`/`zlib` during install).
- Composer, to install dependencies inside `tools/mesh-node`:

```bash
cd tools/mesh-node
composer install
```

This package depends on `Valgorithms/rigmesh` changes adding R1 (`Node::registerIpcOp()`, `Valgorithms\Rigmesh\Service\IpcService`), R3 (`Node::registerNetworkOp()`), and R6 (`Valgorithms\Rigmesh\Tunnel\TunnelServer` / `TunnelClient`). Until those land on `Valgorithms/rigmesh` `master`, `composer install` from GitHub will not resolve them (and `mesh-node` CI stays red until then).

## `host.json` configuration

`"mesh"` is optional and keeps `host.json` at schema 1 (launchers before 2.23 ignore it):

```json
{
  "schema": 1,
  "mesh": {
    "enabled": true,
    "root": "D:/GitHub/byond-server-manager/tools/mesh-node",
    "php": "C:/php-8.6.1/php.exe"
  }
}
```

- `enabled` (boolean): when `false`, the Mesh tab stays visible but the launcher never starts the node.
- `root` (absolute folder): path to this `tools/mesh-node` folder containing `bin/bsm-mesh` and `vendor/autoload.php` (required when `enabled` is `true`).
- `php` (optional absolute file): path to a PHP 8.6+ executable with `sodium`. When set, it is the only interpreter tried. When omitted, the launcher checks `host.json` `bot.php` and then absolute entries on `PATH`.

## Commands

- `php bin/bsm-mesh serve --state <dir> [--listen 127.0.0.1:PORT] [--network-listen HOST:PORT] [--tunnel-listen HOST:PORT] [--tunnel-ports CSV]` - runs the loopback IPC node with persistent identity/trust in `<dir>`, writes `<dir>/ipc.json` and `<dir>/ipc-token`, and prints one JSON line describing `ipc.json` (never the token).
- `php bin/bsm-mesh doctor` - prints the `rigmesh.env.doctor.v1` toolchain report as JSON.

## Registered IPC operations

- `bsm.hello` - sanitized node info (`schema: bsm.mesh.v1`, `version: 0.1.0`, `peer_id`, `os_env`, `php_version`, `network_exposed`, optional `network_address` / `tunnel_address`); also registered as an R3 network op requiring `observe`.
- `bsm.peers` - non-revoked peers from `TrustStore` with granted scopes and saved endpoint metadata.
- `bsm.metrics` - sanitized local or remote (`peer`, or `peer_id` fallback with `peer` precedence) host headroom telemetry (`host_id`, `peer_id`, `online`, `free_cores`, `logical_cores`, `cpu_utilization_pct`, `thermal_celsius`, `battery_pct`, `free_memory_mb`, `total_memory_mb`, `free_disk_mb`, `used_ports`, `features`, `os_env`, `provenance`); also registered as an R3 network op requiring `observe`. `free_cores` stays `null` unless genuinely measured by rigmesh (never substitutes `logical_cores`) so placement fails closed to `unknown`.
- `bsm.panel.snapshot` - sanitized WAN operator panel snapshot (`schema: bsm.panel.v1`, `host_id`, `peer_id`, `regions`, `host_metrics`, `wan_ready`, `tunnels_active`, `provenance`); also registered as an R3 network op requiring `observe`. Each sanitized region emits both `run` and `state` with the same normalized value. Local IPC may update cached regions; network callers are strictly read-only.
- `bsm.panel.action` - strictly allowlisted panel action (`region_id`, `action`: `start`, `stop`, `restart`, `wake`, optional `peer`/`peer_id`) mapped to `lifecycle` scope and queued for `bsm.next` (no arbitrary args or commands); also registered as an R3 network op requiring `lifecycle`. For `stop`, `restart`, and `freeze` (and `clear-travel-hold` under `control`), `MeshActionPolicy` requires `confirmed: true` (strict boolean) and `receipt_id` matching `^[A-Za-z0-9._-]{8,64}$`.
- `bsm.storage.sync` - confined storage sync/planning op (`scope`: `records`, `front_door`, `savestream`, `builds`; `direction`: `plan`, `push`, `pull`) enforcing `save_complete.txt` by default on `savestream`, rejecting traversal/absolute paths/symlinks, and falling back to local SHA-256 chunk planning when no external sync handler is wired; also registered as an R3 network op requiring `control`.
- `bsm.build.delegate` - allowlisted remote DM build delegation (`project`, `target`, optional `peer`, `artifacts_scope: "builds"`) rejecting arbitrary commands/flags/paths, backed by Rigmesh `JobManager` when attached (or an in-memory fallback map otherwise); also registered as an R3 network op requiring `control`.
- `bsm.build.status` - sanitized build job status lookup (`job_id`, optional `peer`) returning `{ ok, job_id, project, target, state, artifacts_scope, updated_at_unix, error_summary?, provenance }`; also registered as an R3 network op requiring `observe`.
- `bsm.build.logs` - sanitized bounded build job log tail (`job_id`, optional `limit` clamped `1..200`, optional `peer`) returning `{ ok, job_id, state, lines, truncated }`; also registered as an R3 network op requiring `observe`.
- `bsm.build.cancel` - idempotent build job cancellation (`job_id`, optional `peer`) returning `{ ok, job_id, state, canceled }`; also registered as an R3 network op requiring `control`.
- `bsm.delegate` - allowlisted sidecar delegation (`ai.translate`, `edge.translate`, `render.view`, `audio.tts_synthesize`) forwarding to a configured local handler or capable peer with `no_capable_peer: true` fail-fast when unavailable; also registered as an R3 network op requiring `control`.
- `bsm.pair.begin` / `bsm.pair.accept` - single-use, TTL-bounded pairing token flow persisting trust and peer endpoints via `PersistentNodeState`.
- `bsm.revoke` - revokes a peer, persists trust, and closes any tunnels targeting that peer.
- `bsm.estop` - calls `Node::panicKill()`, closes all tunnels, and clears/fails pending `bsm.next` and `bsm.invoke` queues; also registered as an R3 network op requiring `lifecycle` scope, `confirmed: true` (strict boolean), and `receipt_id` matching `^[A-Za-z0-9._-]{8,64}$`.
- `bsm.next` / `bsm.reply` - long-poll queue for the launcher's `MeshActionWorker`.
- `bsm.invoke` - outbound IPC forwarding via `TcpTransportClient` and inbound R3 network op (`Node::registerNetworkOp('bsm.invoke', ...)`) enforcing `MeshActionPolicy` verb-to-scope checks and forbidden-flag rejection.
- `bsm.tunnels` - lists or reconciles (`action: "sync"`) loopback-only `TunnelClient` forwards (`game`, `transfer`, `doorman`, `relay_control`, ports `1024..65535`).

Built-in rigmesh operations (`status`, `inventory`, `metrics`, `doctor`, `shutdown`) remain available over the same authenticated loopback connection.

## Security notes

- The IPC listener and all `TunnelClient` forwards bind strictly to `127.0.0.1`.
- `ipc.json` and `ipc-token` are deleted on clean shutdown, and `Node::onStop()` closes all tunnels and cancels pending timers/deferreds.
- Do not commit `ipc.json`, `ipc-token`, `identity.json`, `trust.json`, `peers.json`, or host-specific `host.json` files.

## Tests

```bash
composer test
```

The end-to-end C# to PHP loopback test runs through `tools/server-management/Mesh.Tests` when `MESH_E2E_STATE` points at the state directory of a running `bsm-mesh serve` process (`MESH_E2E_SHUTDOWN=1` also exercises clean `shutdown`).
