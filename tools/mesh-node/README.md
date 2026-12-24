# BSM mesh node (`tools/mesh-node`)

`tools/mesh-node` is BYOND Server Manager's local [rigmesh](https://github.com/Valgorithms/rigmesh) sidecar (`bin/bsm-mesh`). The Civ13 launcher starts it when `host.json` enables `"mesh"` and talks to it over loopback RM01 IPC (`127.0.0.1` only).

In this first slice, networking stays off (`Node::localOnly`): no peer listener is opened, no pairing happens, and the node has no authority to start or stop game servers. Servers continue to start and stop only through the launcher.

## Requirements and setup

- PHP `^8.6` with the `sodium` extension (and standard Composer dependencies such as `zip`/`zlib` during install).
- Composer, to install dependencies inside `tools/mesh-node`:

```bash
cd tools/mesh-node
composer install
```

This package depends on `Valgorithms/rigmesh` changes adding `Node::registerIpcOp()` and `Valgorithms\Rigmesh\Service\IpcService` (`rigmesh serve`). Until those changes land on `Valgorithms/rigmesh` `master`, `composer install` from GitHub will not resolve them; tests run locally against the upstream `ipc-ops-serve` commit (`2777a66`).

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

- `php bin/bsm-mesh serve --state <dir> [--listen 127.0.0.1:PORT]` - runs the loopback IPC node, writes `<dir>/ipc.json` and `<dir>/ipc-token`, and prints one JSON line describing `ipc.json` (never the token).
- `php bin/bsm-mesh doctor` - prints the `rigmesh.env.doctor.v1` toolchain report as JSON.

## Registered IPC operations

- `bsm.hello` - returns sanitized node info (`schema: bsm.mesh.v1`, `version`, `peer_id`, `os_env`, `php_version`, `network_exposed`). No host names, IP addresses, or filesystem paths are returned.

Built-in rigmesh operations (`status`, `inventory`, `doctor`, `shutdown`) remain available over the same authenticated loopback connection.

## Security notes

- The IPC listener binds strictly to `127.0.0.1` and requires the random 64-hex token stored in `<launcher data>/mesh/ipc-token` (owner-only mode `0600` on non-Windows; user-profile ACL under `%LOCALAPPDATA%\Civ13\mesh` on Windows).
- `ipc.json` and `ipc-token` are deleted on clean shutdown.
- Do not commit `ipc.json`, `ipc-token`, or host-specific `host.json` files.

## Tests

```bash
composer test
```

The end-to-end C# to PHP loopback test runs through `tools/server-management/Mesh.Tests` when `MESH_E2E_STATE` points at the state directory of a running `bsm-mesh serve` process (`MESH_E2E_SHUTDOWN=1` also exercises clean `shutdown`).
