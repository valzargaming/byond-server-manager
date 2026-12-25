<?php

declare(strict_types=1);

namespace Valzargaming\BsmMesh;

use Closure;
use InvalidArgumentException;
use React\EventLoop\TimerInterface;
use React\Promise\Deferred;
use React\Promise\PromiseInterface;
use Throwable;
use Valgorithms\Rigmesh\Node;
use Valgorithms\Rigmesh\PersistentNodeState;
use Valgorithms\Rigmesh\Protocol\Enum\CapabilityScope;
use Valgorithms\Rigmesh\Protocol\Framing\Frame;
use Valgorithms\Rigmesh\Protocol\Privacy\PrivacySanitizer;
use Valgorithms\Rigmesh\Security\PairingToken;
use Valgorithms\Rigmesh\Transport\TcpTransportClient;
use Valgorithms\Rigmesh\Tunnel\TunnelClient;

use function React\Promise\resolve;

/**
 * BYOND Server Manager's operations on a rigmesh node. The launcher (Civ13.exe, LocalMesh.cs /
 * MeshControlClient.cs / MeshActionWorker.cs) talks to these over loopback IPC. The node never starts
 * or stops game servers directly: incoming remote actions are scope-checked and queued for bsm.next.
 */
final class MeshApp
{
    public const string VERSION = '0.1.0';
    public const string SCHEMA = 'bsm.mesh.v1';
    public const string PANEL_SCHEMA = 'bsm.panel.v1';

    private const array ALLOWED_SCOPES = ['observe', 'lifecycle', 'control'];
    private const array ALLOWED_TUNNEL_PURPOSES = ['game', 'transfer', 'doorman', 'relay_control'];
    private const array ALLOWED_PROVENANCES = ['measured', 'simulated', 'untested'];
    private const array ALLOWED_SCRIPTS = ['shard_group', 'gaia_host', 'transfer_agent'];
    private const array ALLOWED_PANEL_ACTIONS = ['start', 'stop', 'restart', 'wake'];
    private const array PANEL_ACTION_FORBIDDEN_KEYS = ['args', 'script', 'command', 'cmd', 'flags', 'argv', 'shell'];
    private const array ALLOWED_STORAGE_SCOPES = ['records', 'front_door', 'savestream', 'builds'];
    private const array ALLOWED_STORAGE_DIRECTIONS = ['plan', 'push', 'pull'];
    private const array ALLOWED_DELEGATED_OPS = ['ai.translate', 'edge.translate', 'render.view', 'audio.tts_synthesize'];
    private const array DELEGATED_FORBIDDEN_KEYS = ['command', 'cmd', 'shell', 'argv', 'script', 'flags', 'path', 'cwd', 'env'];
    private const array BUILD_FORBIDDEN_KEYS = ['args', 'script', 'command', 'cmd', 'flags', 'argv', 'shell', 'path', 'cwd', 'env'];
    private const string DEFAULT_SAVESTREAM_MARKER = 'save_complete.txt';
    private const int STORAGE_CHUNK_SIZE = 65536;
    private const int MAX_QUEUED_ACTIONS = 1024;
    private const int MAX_INVOKE_TIMEOUT_MS = 1_800_000;
    private const int MAX_QUEUED_BUILDS = 256;
    private const int MAX_BUILD_LOG_LINES = 200;
    private const int DEFAULT_BUILD_LOG_LIMIT = 50;
    private const int MAX_BUILD_LOG_LINE_BYTES = 1024;
    private const int MAX_DELEGATED_FEATURES = 16;
    private const string JOB_MANAGER_CLASS = 'Valgorithms\\Rigmesh\\Jobs\\JobManager';
    private const array BUILD_TERMINAL_STATES = ['succeeded', 'failed', 'canceled', 'timed_out'];
    private const array BUILD_ALL_STATES = ['queued', 'running', 'succeeded', 'failed', 'canceled', 'timed_out'];
    private const array FORBIDDEN_FLAGS = [
        '--config', '--store', '--peer-store', '--peer-url', '--peer-token-file',
        '--root', '--force', '--skip-countdown', '--unsaved',
    ];
    private const string PEER_ID_PATTERN = '/^[A-Za-z0-9._-]{1,64}$/D';
    private const string REGION_ID_PATTERN = '/^[A-Za-z0-9._-]{1,64}$/D';
    private const string BUILD_ID_PATTERN = '/^[A-Za-z0-9._-]{1,64}$/D';
    private const string JOB_ID_PATTERN = '/^[A-Za-z0-9._-]{1,64}$/D';
    private const string FEATURE_PATTERN = '/^[A-Za-z0-9._-]{1,64}$/D';
    private const string MARKER_NAME_PATTERN = '/^[A-Za-z0-9._-]{1,128}$/D';
    private const string REQUEST_ID_PATTERN = '/^[A-Za-z0-9._-]{1,128}$/D';
    private const string RECEIPT_ID_PATTERN = '/^[A-Za-z0-9._-]{8,64}$/D';
    private const int MAX_ARGS = 16;

    private readonly ?PersistentNodeState $state;
    private readonly TunnelClient $tunnels;
    private readonly ?string $hostId;
    private readonly ?Closure $panelSnapshotProvider;
    private readonly ?Closure $storageSyncHandler;
    private readonly ?string $storageRoot;
    private readonly ?Closure $buildDelegateHandler;
    private readonly ?Closure $sidecarDelegateHandler;

    /** @var array<string, array{token: PairingToken, scopes: list<CapabilityScope>, expires_unix: int}> */
    private array $pendingOffers = [];
    /** @var array<string, true> */
    private array $consumedTokens = [];
    /** @var array<string, int> */
    private array $lastSeen = [];
    /** @var array<string, string> */
    private array $endpoints = [];

    /** @var list<array<string, mixed>> */
    private array $queue = [];
    /**
     * In-memory fallback store for build jobs when no Rigmesh JobManager is attached.
     *
     * @var array<string, array{
     *   job_id: string,
     *   project: string,
     *   target: string,
     *   state: string,
     *   artifacts_scope: string,
     *   source_peer_id: string,
     *   updated_at_unix: int,
     *   error_summary: ?string,
     *   logs: list<string>,
     *   logs_dropped: int,
     *   provenance: string
     * }>
     */
    private array $queuedBuildJobs = [];
    /** @var list<array{deferred: Deferred<Frame>, timer: TimerInterface}> */
    private array $waiters = [];
    /** @var array<string, array{deferred: Deferred<Frame>, timer: TimerInterface, peer_id?: string, is_status?: bool}> */
    private array $pendingInvokes = [];
    /** @var array<string, string> */
    private array $queuedActions = [];
    /** @var list<array<string, mixed>> */
    private array $cachedPanelRegions = [];

    /**
     * @var array<string, array{
     *   purpose: string,
     *   region: string,
     *   host: string,
     *   peer_id: string,
     *   local_port: int,
     *   remote_port: int,
     *   forward_id: string|null,
     *   active: bool,
     *   error: string|null
     * }>
     */
    private array $tunnelSpecs = [];

    /**
     * @param (callable(): array<string, mixed>)|null $panelSnapshotProvider
     * @param (callable(array<string, mixed>): array<string, mixed>)|null $storageSyncHandler
     * @param (callable(array<string, mixed>): array<string, mixed>)|null $buildDelegateHandler
     * @param (callable(string, array<string, mixed>, string): (Frame|array<string, mixed>))|null $sidecarDelegateHandler
     */
    public function __construct(
        private readonly Node $node,
        ?PersistentNodeState $state = null,
        ?TunnelClient $tunnels = null,
        ?string $hostId = null,
        ?callable $panelSnapshotProvider = null,
        ?callable $storageSyncHandler = null,
        ?string $storageRoot = null,
        ?callable $buildDelegateHandler = null,
        ?callable $sidecarDelegateHandler = null,
    ) {
        $this->state = $state;
        $this->tunnels = $tunnels ?? new TunnelClient($node->identity, $node->trustStore, $node->loop);
        $rawHostId = $hostId ?? getenv('CIV13_HOST_ID');
        $trimmedHostId = is_string($rawHostId) ? trim($rawHostId) : '';
        $this->hostId = $trimmedHostId !== '' && preg_match(self::PEER_ID_PATTERN, $trimmedHostId) === 1
            ? $trimmedHostId
            : null;
        $this->panelSnapshotProvider = $panelSnapshotProvider !== null ? $panelSnapshotProvider(...) : null;
        $this->storageSyncHandler = $storageSyncHandler !== null ? $storageSyncHandler(...) : null;
        $rawStorageRoot = $storageRoot ?? getenv('CIV13_STORAGE_ROOT');
        $trimmedStorageRoot = is_string($rawStorageRoot) ? trim($rawStorageRoot) : '';
        $this->storageRoot = $trimmedStorageRoot !== '' ? $trimmedStorageRoot : null;
        $this->buildDelegateHandler = $buildDelegateHandler !== null ? $buildDelegateHandler(...) : null;
        $this->sidecarDelegateHandler = $sidecarDelegateHandler !== null ? $sidecarDelegateHandler(...) : null;
        if ($this->state !== null) {
            $this->endpoints = $this->state->loadPeerEndpoints();
        }
    }

    /**
     * @param (callable(): array<string, mixed>)|null $panelSnapshotProvider
     * @param (callable(array<string, mixed>): array<string, mixed>)|null $storageSyncHandler
     * @param (callable(array<string, mixed>): array<string, mixed>)|null $buildDelegateHandler
     * @param (callable(string, array<string, mixed>, string): (Frame|array<string, mixed>))|null $sidecarDelegateHandler
     */
    public static function register(
        Node $node,
        ?PersistentNodeState $state = null,
        ?TunnelClient $tunnels = null,
        ?string $hostId = null,
        ?callable $panelSnapshotProvider = null,
        ?callable $storageSyncHandler = null,
        ?string $storageRoot = null,
        ?callable $buildDelegateHandler = null,
        ?callable $sidecarDelegateHandler = null,
    ): self {
        $app = new self(
            $node,
            $state,
            $tunnels,
            $hostId,
            $panelSnapshotProvider,
            $storageSyncHandler,
            $storageRoot,
            $buildDelegateHandler,
            $sidecarDelegateHandler,
        );
        $node->registerIpcOp('bsm.hello', $app->hello(...));
        $node->registerIpcOp('bsm.peers', $app->peers(...));
        $node->registerIpcOp('bsm.metrics', $app->metricsIpc(...));
        $node->registerIpcOp('bsm.panel.snapshot', $app->panelSnapshotIpc(...));
        $node->registerIpcOp('bsm.panel.action', $app->panelActionIpc(...));
        $node->registerIpcOp('bsm.storage.sync', $app->storageSyncIpc(...));
        $node->registerIpcOp('bsm.build.delegate', $app->buildDelegateIpc(...));
        $node->registerIpcOp('bsm.build.status', $app->buildStatusIpc(...));
        $node->registerIpcOp('bsm.build.logs', $app->buildLogsIpc(...));
        $node->registerIpcOp('bsm.build.cancel', $app->buildCancelIpc(...));
        $node->registerIpcOp('bsm.delegate', $app->delegateIpc(...));
        $node->registerIpcOp('bsm.pair.begin', $app->pairBegin(...));
        $node->registerIpcOp('bsm.pair.accept', $app->pairAccept(...));
        $node->registerIpcOp('bsm.revoke', $app->revoke(...));
        $node->registerIpcOp('bsm.estop', $app->estop(...));
        $node->registerIpcOp('bsm.next', $app->next(...));
        $node->registerIpcOp('bsm.reply', $app->reply(...));
        $node->registerIpcOp('bsm.invoke', $app->invokeIpc(...));
        $node->registerIpcOp('bsm.tunnels', $app->handleTunnels(...));

        $node->registerNetworkOp('bsm.hello', CapabilityScope::Observe, $app->helloNetwork(...));
        $node->registerNetworkOp('bsm.metrics', CapabilityScope::Observe, $app->metricsNetwork(...));
        $node->registerNetworkOp('bsm.panel.snapshot', CapabilityScope::Observe, $app->panelSnapshotNetwork(...));
        $node->registerNetworkOp('bsm.panel.action', CapabilityScope::Lifecycle, $app->panelActionNetwork(...));
        $node->registerNetworkOp('bsm.estop', CapabilityScope::Lifecycle, $app->estopNetwork(...));
        $node->registerNetworkOp('bsm.storage.sync', CapabilityScope::Control, $app->storageSyncNetwork(...));
        $node->registerNetworkOp('bsm.build.delegate', CapabilityScope::Control, $app->buildDelegateNetwork(...));
        $node->registerNetworkOp('bsm.build.status', CapabilityScope::Observe, $app->buildStatusNetwork(...));
        $node->registerNetworkOp('bsm.build.logs', CapabilityScope::Observe, $app->buildLogsNetwork(...));
        $node->registerNetworkOp('bsm.build.cancel', CapabilityScope::Control, $app->buildCancelNetwork(...));
        $node->registerNetworkOp('bsm.delegate', CapabilityScope::Control, $app->delegateNetwork(...));
        $node->registerNetworkOp('bsm.invoke', self::resolveInvokeScope(...), $app->invokeNetwork(...));
        $node->onStop($app->shutdown(...));

        return $app;
    }

    /**
     * @return PromiseInterface<Frame>
     */
    public function hello(Frame $request): PromiseInterface
    {
        return $this->node->status()->then(function (array $status): Frame {
            $header = [
                'ok' => true,
                'schema' => self::SCHEMA,
                'version' => self::VERSION,
                'peer_id' => (string) ($status['peer_id'] ?? ''),
                'os_env' => (string) ($status['os_env'] ?? ''),
                'php_version' => PHP_VERSION,
                'network_exposed' => (bool) ($status['network_exposed'] ?? false),
            ];
            if ($this->node->networkAddress() !== null) {
                $header['network_address'] = $this->node->networkAddress();
            }
            if ($this->node->tunnelServerAddress() !== null) {
                $header['tunnel_address'] = $this->node->tunnelServerAddress();
            }

            return new Frame($header);
        });
    }

    /**
     * Inbound R3 network handler for `bsm.hello` (scope: `observe`).
     *
     * @return PromiseInterface<Frame>
     */
    public function helloNetwork(Frame $frame, string $remotePeerId): PromiseInterface
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return resolve(new Frame(['error' => 'untrusted peer']));
        }
        if (!in_array(CapabilityScope::Observe, $peer->grantedScopes, true)) {
            return resolve(new Frame(['error' => 'missing observe scope']));
        }
        $this->lastSeen[$remotePeerId] = time();

        return $this->hello($frame);
    }

    public function peers(Frame $request): Frame
    {
        $endpoints = $this->currentEndpoints();
        $rows = [];
        foreach ($this->node->trustStore->all() as $peer) {
            if ($peer->revoked) {
                continue;
            }
            $lastSeen = $this->lastSeen[$peer->peerId] ?? null;
            $row = [
                'peer_id' => $peer->peerId,
                'label' => $peer->label,
                'connected' => $lastSeen !== null && (time() - $lastSeen) <= 300,
                'scopes' => array_values(array_map(static fn (CapabilityScope $s): string => $s->value, $peer->grantedScopes)),
            ];
            if ($lastSeen !== null) {
                $row['last_seen_unix'] = $lastSeen;
            }
            if (isset($endpoints[$peer->peerId])) {
                $row['address'] = $endpoints[$peer->peerId];
            }
            $rows[] = $row;
        }

        return new Frame(['ok' => true, 'peers' => $rows]);
    }

    /**
     * Local or remote peer host headroom telemetry (`bsm.metrics`).
     * Never substitutes `logical_cores` for `free_cores`: unmeasured headroom stays null.
     *
     * @return PromiseInterface<Frame>
     */
    public function metricsIpc(Frame $request): PromiseInterface
    {
        $peerId = self::resolveTargetPeer($request->header);
        if ($peerId === null || $peerId === '') {
            return resolve(new Frame(['ok' => true, ...$this->buildMetrics()]));
        }
        if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1) {
            return resolve(new Frame(['error' => 'invalid peer id']));
        }
        if ($peerId === $this->node->identity->peerId) {
            return resolve(new Frame(['ok' => true, ...$this->buildMetrics()]));
        }
        $peer = $this->node->trustStore->get($peerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return resolve(new Frame(['error' => 'peer is not trusted or has been revoked']));
        }
        $endpoints = $this->currentEndpoints();
        if (!isset($endpoints[$peerId])) {
            return resolve(new Frame(['error' => 'no endpoint configured for peer ' . $peerId]));
        }

        $timeoutMs = is_int($request->header['timeout_ms'] ?? null)
            ? max(1000, min(30_000, $request->header['timeout_ms']))
            : 5_000;

        $client = new TcpTransportClient(
            'tcp://' . $endpoints[$peerId],
            $this->node->identity,
            $this->node->trustStore,
            $timeoutMs / 1000.0,
            $this->node->loop,
        );

        return $client->sendFrame(new Frame(['op' => 'bsm.metrics']))->then(
            function (Frame $reply) use ($peerId): Frame {
                $this->lastSeen[$peerId] = time();

                return $reply;
            },
            static fn (Throwable $e): Frame => new Frame([
                'ok' => false,
                'timed_out' => str_contains(strtolower($e->getMessage()), 'timed out'),
                'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
            ]),
        );
    }

    /**
     * Inbound R3 network handler for `bsm.metrics` (scope: `observe`).
     */
    public function metricsNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['error' => 'untrusted peer']);
        }
        $this->lastSeen[$remotePeerId] = time();

        return new Frame(['ok' => true, ...$this->buildMetrics()]);
    }

    /**
     * @return array{
     *   host_id: ?string,
     *   peer_id: string,
     *   online: true,
     *   free_cores: ?float,
     *   logical_cores: ?int,
     *   cpu_utilization_pct: ?float,
     *   thermal_celsius: ?float,
     *   battery_pct: ?int,
     *   free_memory_mb: ?float,
     *   total_memory_mb: ?float,
     *   free_disk_mb: ?float,
     *   used_ports: list<int>,
     *   features: list<string>,
     *   os_env: string,
     *   provenance: string
     * }
     */
    private function buildMetrics(): array
    {
        $raw = method_exists($this->node, 'hostMetrics') ? $this->node->hostMetrics() : [];
        $logicalCores = is_int($raw['logical_cores'] ?? null) && $raw['logical_cores'] > 0
            ? $raw['logical_cores']
            : null;
        $freeCores = self::sanitizeNonNegativeFloat($raw['free_cores'] ?? null, 2);
        $cpuUtilizationPct = self::sanitizeBoundedFloat($raw['cpu_utilization_pct'] ?? null, 0.0, 100.0, 1);
        $thermalCelsius = self::sanitizeBoundedFloat($raw['thermal_celsius'] ?? null, -50.0, 200.0, 1);
        $batteryPct = self::sanitizeBoundedInt($raw['battery_pct'] ?? null, 0, 100);
        $freeMemoryMb = self::sanitizeNonNegativeFloat($raw['free_memory_mb'] ?? null, 1);
        $totalMemoryMb = self::sanitizeNonNegativeFloat($raw['total_memory_mb'] ?? null, 1);
        $freeDiskMb = self::sanitizeNonNegativeFloat($raw['free_disk_mb'] ?? null, 1);

        $usedPortsMap = [];
        foreach ($this->tunnelSpecs as $spec) {
            if ($spec['active'] && $spec['local_port'] >= 1024 && $spec['local_port'] <= 65535) {
                $usedPortsMap[$spec['local_port']] = true;
            }
        }
        $usedPorts = array_keys($usedPortsMap);
        sort($usedPorts, SORT_NUMERIC);

        $features = [];
        $rawFeatures = $this->state?->loadVerifiedFeatures() ?? [];
        foreach ($rawFeatures as $feature) {
            if (!is_string($feature)) {
                continue;
            }
            $clean = trim($feature);
            if ($clean === '' || strlen($clean) > 64 || preg_match('/[\x00-\x1f\x7f]/', $clean) === 1) {
                continue;
            }
            if (!in_array($clean, $features, true)) {
                $features[] = $clean;
            }
        }

        $rawOsEnv = $raw['os_env'] ?? null;
        $osEnv = is_string($rawOsEnv) && $rawOsEnv !== '' ? $rawOsEnv : $this->node->osEnv->value;

        $rawProvenance = $raw['provenance'] ?? null;
        $provenance = is_string($rawProvenance) && in_array($rawProvenance, self::ALLOWED_PROVENANCES, true)
            ? $rawProvenance
            : 'untested';

        return [
            'host_id' => $this->hostId,
            'peer_id' => $this->node->identity->peerId,
            'online' => true,
            'free_cores' => $freeCores,
            'logical_cores' => $logicalCores,
            'cpu_utilization_pct' => $cpuUtilizationPct,
            'thermal_celsius' => $thermalCelsius,
            'battery_pct' => $batteryPct,
            'free_memory_mb' => $freeMemoryMb,
            'total_memory_mb' => $totalMemoryMb,
            'free_disk_mb' => $freeDiskMb,
            'used_ports' => $usedPorts,
            'features' => $features,
            'os_env' => $osEnv,
            'provenance' => $provenance,
        ];
    }

    private static function sanitizeNonNegativeFloat(mixed $value, int $precision): ?float
    {
        if (!is_int($value) && !is_float($value)) {
            return null;
        }
        $float = (float) $value;
        if (!is_finite($float) || $float < 0.0) {
            return null;
        }

        return round($float, $precision);
    }

    private static function sanitizeBoundedFloat(mixed $value, float $min, float $max, int $precision): ?float
    {
        if (!is_int($value) && !is_float($value)) {
            return null;
        }
        $float = (float) $value;
        if (!is_finite($float) || $float < $min || $float > $max) {
            return null;
        }

        return round($float, $precision);
    }

    private static function sanitizeBoundedInt(mixed $value, int $min, int $max): ?int
    {
        if (!is_int($value) || $value < $min || $value > $max) {
            return null;
        }

        return $value;
    }

    /**
     * Local or remote WAN operator panel snapshot (`bsm.panel.snapshot`).
     * Local IPC callers may pass a sanitized `regions` array to update the cached snapshot.
     *
     * @return PromiseInterface<Frame>
     */
    public function panelSnapshotIpc(Frame $request): PromiseInterface
    {
        $peerId = self::resolveTargetPeer($request->header);
        if ($peerId !== null && $peerId !== '' && $peerId !== $this->node->identity->peerId) {
            if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1) {
                return resolve(new Frame(['error' => 'invalid peer id']));
            }
            $peer = $this->node->trustStore->get($peerId);
            if ($peer === null || $peer->revoked || $peer->isExpired()) {
                return resolve(new Frame(['error' => 'peer is not trusted or has been revoked']));
            }
            $endpoints = $this->currentEndpoints();
            if (!isset($endpoints[$peerId])) {
                return resolve(new Frame(['error' => 'no endpoint configured for peer ' . $peerId]));
            }
            $timeoutMs = is_int($request->header['timeout_ms'] ?? null)
                ? max(1000, min(30_000, $request->header['timeout_ms']))
                : 5_000;
            $client = new TcpTransportClient(
                'tcp://' . $endpoints[$peerId],
                $this->node->identity,
                $this->node->trustStore,
                $timeoutMs / 1000.0,
                $this->node->loop,
            );

            return $client->sendFrame(new Frame(['op' => 'bsm.panel.snapshot']))->then(
                function (Frame $reply) use ($peerId): Frame {
                    $this->lastSeen[$peerId] = time();

                    return $reply;
                },
                static fn (Throwable $e): Frame => new Frame([
                    'ok' => false,
                    'timed_out' => str_contains(strtolower($e->getMessage()), 'timed out'),
                    'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
                ]),
            );
        }

        if (array_key_exists('regions', $request->header)) {
            $rawRegions = $request->header['regions'];
            if (!is_array($rawRegions)) {
                return resolve(new Frame(['error' => 'regions must be an array']));
            }
            $sanitized = [];
            foreach ($rawRegions as $entry) {
                if (!is_array($entry)) {
                    return resolve(new Frame(['error' => 'each region entry must be an object']));
                }
                $clean = self::sanitizePanelRegion($entry);
                if ($clean !== null) {
                    $sanitized[] = $clean;
                }
            }
            $this->cachedPanelRegions = $sanitized;
        }

        return resolve(new Frame($this->buildPanelSnapshot()));
    }

    /**
     * Inbound R3 network handler for `bsm.panel.snapshot` (scope: `observe`).
     * Network callers may only read; they cannot mutate cached panel state.
     */
    public function panelSnapshotNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['error' => 'untrusted peer']);
        }
        $this->lastSeen[$remotePeerId] = time();

        return new Frame($this->buildPanelSnapshot());
    }

    /**
     * @return array{
     *   ok: true,
     *   schema: string,
     *   host_id: ?string,
     *   peer_id: string,
     *   regions: list<array<string, mixed>>,
     *   host_metrics: array<string, mixed>,
     *   wan_ready: bool,
     *   tunnels_active: int,
     *   provenance: string
     * }
     */
    private function buildPanelSnapshot(): array
    {
        $metrics = $this->buildMetrics();
        $regions = $this->cachedPanelRegions;
        $provenance = $metrics['provenance'];

        if ($this->panelSnapshotProvider !== null) {
            $provided = ($this->panelSnapshotProvider)();
            if (is_array($provided)) {
                if (is_array($provided['regions'] ?? null)) {
                    $sanitized = [];
                    foreach ($provided['regions'] as $entry) {
                        if (is_array($entry)) {
                            $clean = self::sanitizePanelRegion($entry);
                            if ($clean !== null) {
                                $sanitized[] = $clean;
                            }
                        }
                    }
                    $regions = $sanitized;
                }
                $rawProv = $provided['provenance'] ?? null;
                if (is_string($rawProv) && in_array($rawProv, self::ALLOWED_PROVENANCES, true)) {
                    $provenance = $rawProv;
                }
            }
        }

        $tunnelsActive = 0;
        foreach ($this->tunnelSpecs as $spec) {
            if ($spec['active']) {
                $tunnelsActive++;
            }
        }

        $wanReady = !$this->node->policy->isEmergencyStopped()
            && ($this->node->isNetworkListening() || $this->node->policy->wanEnabled || $this->node->tunnelServerAddress() !== null);

        return [
            'ok' => true,
            'schema' => self::PANEL_SCHEMA,
            'host_id' => $this->hostId,
            'peer_id' => $this->node->identity->peerId,
            'regions' => $regions,
            'host_metrics' => $metrics,
            'wan_ready' => $wanReady,
            'tunnels_active' => $tunnelsActive,
            'provenance' => $provenance,
        ];
    }

    /**
     * @param array<string, mixed> $raw
     * @return array<string, mixed>|null
     */
    private static function sanitizePanelRegion(array $raw): ?array
    {
        $id = $raw['id'] ?? $raw['region_id'] ?? null;
        if (!is_string($id) || preg_match(self::REGION_ID_PATTERN, $id) !== 1 || str_contains($id, '..')) {
            return null;
        }
        $clean = ['id' => $id];

        $name = self::sanitizeShortText($raw['name'] ?? null, 64);
        if ($name !== null) {
            $clean['name'] = $name;
        }
        $rawRun = $raw['run'] ?? $raw['state'] ?? null;
        if (is_string($rawRun)) {
            $run = strtolower(trim($rawRun));
            if (preg_match('/^[a-z0-9_-]{1,32}$/D', $run) === 1) {
                $clean['run'] = $run;
                $clean['state'] = $run;
            }
        }
        $players = $raw['players'] ?? null;
        if ($players === null) {
            $clean['players'] = null;
        } elseif (is_int($players) && $players >= 0) {
            $clean['players'] = $players;
        }
        if (is_bool($raw['mainland'] ?? null)) {
            $clean['mainland'] = $raw['mainland'];
        }
        $host = $raw['host'] ?? null;
        if (is_string($host) && preg_match(self::PEER_ID_PATTERN, $host) === 1) {
            $clean['host'] = $host;
        }
        $lastSave = self::sanitizeShortText($raw['last_save'] ?? $raw['lastSave'] ?? null, 64);
        if ($lastSave !== null) {
            $clean['last_save'] = $lastSave;
        }
        $build = self::sanitizeShortText($raw['build'] ?? null, 32);
        if ($build !== null) {
            $clean['build'] = $build;
        }
        $problemsCount = $raw['problems_count'] ?? null;
        if (is_int($problemsCount) && $problemsCount >= 0) {
            $clean['problems_count'] = $problemsCount;
        } elseif (is_array($raw['problems'] ?? null)) {
            $clean['problems_count'] = count($raw['problems']);
        } else {
            $clean['problems_count'] = 0;
        }

        return $clean;
    }

    private static function sanitizeShortText(mixed $value, int $maxLen): ?string
    {
        if (!is_string($value)) {
            return null;
        }
        $sanitized = PrivacySanitizer::sanitizeString($value);
        $stripped = preg_replace('/[\x00-\x1f\x7f]/', '', $sanitized);
        if (!is_string($stripped)) {
            return null;
        }
        $trimmed = trim($stripped);
        if ($trimmed === '') {
            return null;
        }

        return substr($trimmed, 0, $maxLen);
    }

    /**
     * @param array<string, mixed> $decoded
     */
    private function updateCachedPanelFromStatus(array $decoded): void
    {
        if (is_array($decoded['regions'] ?? null)) {
            $sanitized = [];
            foreach ($decoded['regions'] as $entry) {
                if (is_array($entry)) {
                    $clean = self::sanitizePanelRegion($entry);
                    if ($clean !== null) {
                        $sanitized[] = $clean;
                    }
                }
            }
            if ($sanitized !== []) {
                $this->cachedPanelRegions = $sanitized;
            }

            return;
        }

        $single = self::sanitizePanelRegion($decoded);
        if ($single === null) {
            return;
        }
        $updated = false;
        foreach ($this->cachedPanelRegions as $idx => $existing) {
            if (($existing['id'] ?? null) === $single['id']) {
                $this->cachedPanelRegions[$idx] = $single;
                $updated = true;
                break;
            }
        }
        if (!$updated) {
            $this->cachedPanelRegions[] = $single;
        }
    }

    /**
     * Allowlisted WAN operator panel action (`bsm.panel.action`).
     * Validates `region_id` and `action` (`start`|`stop`|`restart`|`wake` only), checks policy,
     * and queues locally for `bsm.next` (or forwards to a trusted remote peer when `peer` is set).
     *
     * @return PromiseInterface<Frame>
     */
    public function panelActionIpc(Frame $request): PromiseInterface
    {
        try {
            $validated = self::validatePanelAction($request);
        } catch (InvalidArgumentException $e) {
            return resolve(new Frame(['error' => $e->getMessage()]));
        }

        $peerId = self::resolveTargetPeer($request->header);
        if ($peerId !== null && $peerId !== '' && $peerId !== $this->node->identity->peerId) {
            if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1) {
                return resolve(new Frame(['error' => 'invalid peer id']));
            }
            $peer = $this->node->trustStore->get($peerId);
            if ($peer === null || $peer->revoked || $peer->isExpired()) {
                return resolve(new Frame(['error' => 'peer is not trusted or has been revoked']));
            }
            $endpoints = $this->currentEndpoints();
            if (!isset($endpoints[$peerId])) {
                return resolve(new Frame(['error' => 'no endpoint configured for peer ' . $peerId]));
            }
            $timeoutMs = is_int($request->header['timeout_ms'] ?? null)
                ? max(1000, min(30_000, $request->header['timeout_ms']))
                : 5_000;
            $wireHeader = [
                'op' => 'bsm.panel.action',
                'region_id' => $validated['region_id'],
                'action' => $validated['action'],
            ];
            if (($request->header['confirmed'] ?? false) === true) {
                $wireHeader['confirmed'] = true;
                if (is_string($request->header['receipt_id'] ?? null) && preg_match(self::RECEIPT_ID_PATTERN, $request->header['receipt_id']) === 1) {
                    $wireHeader['receipt_id'] = $request->header['receipt_id'];
                }
            }

            $client = new TcpTransportClient(
                'tcp://' . $endpoints[$peerId],
                $this->node->identity,
                $this->node->trustStore,
                $timeoutMs / 1000.0,
                $this->node->loop,
            );

            return $client->sendFrame(new Frame($wireHeader))->then(
                function (Frame $reply) use ($peerId): Frame {
                    $this->lastSeen[$peerId] = time();

                    return $reply;
                },
                static fn (Throwable $e): Frame => new Frame([
                    'ok' => false,
                    'timed_out' => str_contains(strtolower($e->getMessage()), 'timed out'),
                    'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
                ]),
            );
        }

        $requestId = $this->enqueuePanelAction(
            $validated,
            $request,
            $this->node->identity->peerId,
            [CapabilityScope::Lifecycle->value],
        );
        if ($requestId === null) {
            return resolve(new Frame(['error' => 'action queue is full']));
        }

        return resolve(new Frame([
            'ok' => true,
            'action' => $validated['action'],
            'region_id' => $validated['region_id'],
            'queued' => true,
            'request_id' => $requestId,
        ]));
    }

    /**
     * Inbound R3 network handler for `bsm.panel.action` (scope: `lifecycle`).
     */
    public function panelActionNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Lifecycle, $peer->grantedScopes, true)) {
            return new Frame(['error' => 'missing lifecycle scope']);
        }
        $this->lastSeen[$remotePeerId] = time();

        try {
            $validated = self::validatePanelAction($frame);
        } catch (InvalidArgumentException $e) {
            return new Frame(['error' => $e->getMessage()]);
        }

        $granted = array_values(array_map(static fn (CapabilityScope $s): string => $s->value, $peer->grantedScopes));
        $requestId = $this->enqueuePanelAction($validated, $frame, $remotePeerId, $granted);
        if ($requestId === null) {
            return new Frame(['error' => 'action queue is full']);
        }

        return new Frame([
            'ok' => true,
            'action' => $validated['action'],
            'region_id' => $validated['region_id'],
            'queued' => true,
            'request_id' => $requestId,
        ]);
    }

    /**
     * @return array{region_id: string, action: string, verb: string, args: list<string>}
     */
    private static function validatePanelAction(Frame $frame): array
    {
        foreach (self::PANEL_ACTION_FORBIDDEN_KEYS as $forbiddenKey) {
            if (array_key_exists($forbiddenKey, $frame->header)) {
                throw new InvalidArgumentException('arbitrary args or commands are not allowed in bsm.panel.action');
            }
        }
        $regionId = $frame->header['region_id'] ?? null;
        if (!is_string($regionId) || preg_match(self::REGION_ID_PATTERN, $regionId) !== 1 || str_contains($regionId, '..')) {
            throw new InvalidArgumentException('invalid region_id');
        }
        $action = $frame->header['action'] ?? null;
        if (!is_string($action) || !in_array($action, self::ALLOWED_PANEL_ACTIONS, true)) {
            throw new InvalidArgumentException('invalid panel action');
        }

        $verb = $action === 'wake' ? 'thaw' : $action;
        $args = [$verb, '--region', $regionId];
        $requiredScope = self::resolveInvokeScope(new Frame([
            'script' => 'shard_group',
            'region' => $regionId,
            'args' => $args,
        ]));
        if ($requiredScope !== CapabilityScope::Lifecycle) {
            throw new InvalidArgumentException('panel action must map to lifecycle scope');
        }

        return [
            'region_id' => $regionId,
            'action' => $action,
            'verb' => $verb,
            'args' => $args,
        ];
    }

    /**
     * @param array{region_id: string, action: string, verb: string, args: list<string>} $validated
     * @param list<string> $grantedScopes
     */
    private function enqueuePanelAction(array $validated, Frame $frame, string $sourcePeerId, array $grantedScopes): ?string
    {
        if ($this->waiters === [] && count($this->queue) >= self::MAX_QUEUED_ACTIONS) {
            return null;
        }

        // Always generate request IDs server-side to prevent cross-peer collision or hijack.
        $requestId = 'pnl-' . bin2hex(random_bytes(8));

        $timeoutMs = is_int($frame->header['timeout_ms'] ?? null)
            ? max(1000, min(self::MAX_INVOKE_TIMEOUT_MS, $frame->header['timeout_ms']))
            : 30_000;

        $item = [
            'request_id' => $requestId,
            'peer_id' => $sourcePeerId,
            'source' => 'bsm.panel.action',
            'action' => $validated['action'],
            'region_id' => $validated['region_id'],
            'region' => $validated['region_id'],
            'script' => 'shard_group',
            'args' => $validated['args'],
            'scopes' => $grantedScopes,
            'confirmed' => ($frame->header['confirmed'] ?? false) === true,
            'timeout_ms' => $timeoutMs,
        ];
        if (is_string($frame->header['receipt_id'] ?? null) && preg_match(self::RECEIPT_ID_PATTERN, $frame->header['receipt_id']) === 1) {
            $item['receipt_id'] = $frame->header['receipt_id'];
        }

        if (count($this->queuedActions) >= self::MAX_QUEUED_ACTIONS) {
            array_shift($this->queuedActions);
        }
        $this->queuedActions[$requestId] = $sourcePeerId;

        if ($this->waiters !== []) {
            $waiter = array_shift($this->waiters);
            $this->node->loop->cancelTimer($waiter['timer']);
            $waiter['deferred']->resolve(new Frame(['ok' => true, 'request' => $item]));
        } else {
            $this->queue[] = $item;
        }

        return $requestId;
    }

    /**
     * Confined storage sync/planning op (`bsm.storage.sync`).
     */
    public function storageSyncIpc(Frame $request): Frame
    {
        return new Frame($this->executeStorageSync($request->header));
    }

    /**
     * Inbound R3 network handler for `bsm.storage.sync` (scope: `control`).
     */
    public function storageSyncNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Control, $peer->grantedScopes, true)) {
            return new Frame(['error' => 'missing control scope']);
        }
        $this->lastSeen[$remotePeerId] = time();

        return new Frame($this->executeStorageSync($frame->header));
    }

    /**
     * @param array<string, mixed> $header
     * @return array<string, mixed>
     */
    private function executeStorageSync(array $header): array
    {
        $scope = $header['scope'] ?? null;
        if (!is_string($scope) || !in_array($scope, self::ALLOWED_STORAGE_SCOPES, true)) {
            return ['error' => 'invalid storage scope'];
        }
        $direction = $header['direction'] ?? null;
        if (!is_string($direction) || !in_array($direction, self::ALLOWED_STORAGE_DIRECTIONS, true)) {
            return ['error' => 'invalid storage direction'];
        }

        $requiredMarker = null;
        if (array_key_exists('required_marker', $header) && $header['required_marker'] !== null) {
            if (!is_string($header['required_marker'])) {
                return ['error' => 'invalid required_marker'];
            }
            $trimmedMarker = trim($header['required_marker']);
            if ($trimmedMarker !== '') {
                if (preg_match(self::MARKER_NAME_PATTERN, $trimmedMarker) !== 1 || str_contains($trimmedMarker, '..')) {
                    return ['error' => 'invalid required_marker'];
                }
                $requiredMarker = $trimmedMarker;
            }
        }
        if ($scope === 'savestream' && $requiredMarker === null) {
            $requiredMarker = self::DEFAULT_SAVESTREAM_MARKER;
        }

        $targetPeer = null;
        if (array_key_exists('target_peer', $header) && $header['target_peer'] !== null && $header['target_peer'] !== '') {
            if (!is_string($header['target_peer']) || preg_match(self::PEER_ID_PATTERN, $header['target_peer']) !== 1) {
                return ['error' => 'invalid target_peer'];
            }
            $targetPeer = $header['target_peer'];
        }

        $relPath = '';
        if (array_key_exists('rel_path', $header) && $header['rel_path'] !== null) {
            if (!is_string($header['rel_path'])) {
                return ['error' => 'invalid rel_path'];
            }
            try {
                $relPath = self::validateRelativeStoragePath($header['rel_path']);
            } catch (InvalidArgumentException $e) {
                return ['error' => $e->getMessage()];
            }
        }

        $checkpointId = null;
        if (array_key_exists('checkpoint_id', $header) && $header['checkpoint_id'] !== null && $header['checkpoint_id'] !== '') {
            if (
                !is_string($header['checkpoint_id'])
                || preg_match(self::REQUEST_ID_PATTERN, $header['checkpoint_id']) !== 1
                || str_contains($header['checkpoint_id'], '..')
            ) {
                return ['error' => 'invalid checkpoint_id'];
            }
            $checkpointId = $header['checkpoint_id'];
        }

        if ($this->storageSyncHandler !== null) {
            $rawResult = ($this->storageSyncHandler)([
                'scope' => $scope,
                'direction' => $direction,
                'required_marker' => $requiredMarker,
                'target_peer' => $targetPeer,
                'rel_path' => $relPath,
                'checkpoint_id' => $checkpointId,
                'storage_root' => $this->storageRoot,
            ]);
            if (!is_array($rawResult)) {
                return ['error' => 'invalid storage sync handler result'];
            }
            $result = [
                'ok' => (bool) ($rawResult['ok'] ?? false),
                'scope' => $scope,
                'direction' => $direction,
                'ready' => (bool) ($rawResult['ready'] ?? false),
                'checkpoint_id' => is_string($rawResult['checkpoint_id'] ?? null) ? $rawResult['checkpoint_id'] : $checkpointId,
                'files_count' => is_int($rawResult['files_count'] ?? null) && $rawResult['files_count'] >= 0 ? $rawResult['files_count'] : 0,
                'total_bytes' => is_int($rawResult['total_bytes'] ?? null) && $rawResult['total_bytes'] >= 0 ? $rawResult['total_bytes'] : 0,
                'bytes_transferred' => is_int($rawResult['bytes_transferred'] ?? null) && $rawResult['bytes_transferred'] >= 0 ? $rawResult['bytes_transferred'] : 0,
                'deduped_bytes' => is_int($rawResult['deduped_bytes'] ?? null) && $rawResult['deduped_bytes'] >= 0 ? $rawResult['deduped_bytes'] : 0,
                'provenance' => is_string($rawResult['provenance'] ?? null) && in_array($rawResult['provenance'], self::ALLOWED_PROVENANCES, true)
                    ? $rawResult['provenance']
                    : 'untested',
            ];
            if (is_string($rawResult['missing_marker'] ?? null) && $rawResult['missing_marker'] !== '') {
                $result['missing_marker'] = $rawResult['missing_marker'];
            }
            if (is_string($rawResult['error'] ?? null) && $rawResult['error'] !== '') {
                $result['error'] = PrivacySanitizer::sanitizeString($rawResult['error']);
            }

            return $result;
        }

        return $this->planLocalStorageSync($scope, $direction, $requiredMarker, $relPath, $checkpointId);
    }

    private static function validateRelativeStoragePath(string $raw): string
    {
        if ($raw === '') {
            return '';
        }
        if (preg_match('/[\x00\r\n]/', $raw) === 1) {
            throw new InvalidArgumentException('invalid rel_path');
        }
        if (str_contains($raw, '\\') || preg_match('#^(?:[A-Za-z]:|/)#', $raw) === 1) {
            throw new InvalidArgumentException('rel_path must be a relative POSIX path');
        }
        $segments = explode('/', $raw);
        $clean = [];
        foreach ($segments as $segment) {
            if ($segment === '' || $segment === '.') {
                continue;
            }
            if ($segment === '..') {
                throw new InvalidArgumentException('rel_path must not contain parent traversal');
            }
            $clean[] = $segment;
        }

        return implode('/', $clean);
    }

    /**
     * Local fallback SHA-256 chunk planner over the confined storage root when no
     * external CheckpointSyncService handler is wired.
     *
     * @return array<string, mixed>
     */
    private function planLocalStorageSync(
        string $scope,
        string $direction,
        ?string $requiredMarker,
        string $relPath,
        ?string $checkpointId,
    ): array {
        if ($this->storageRoot === null) {
            $reply = [
                'ok' => $direction === 'plan',
                'scope' => $scope,
                'direction' => $direction,
                'ready' => false,
                'checkpoint_id' => $checkpointId,
                'files_count' => 0,
                'total_bytes' => 0,
                'bytes_transferred' => 0,
                'deduped_bytes' => 0,
                'provenance' => 'untested',
            ];
            if ($direction !== 'plan') {
                $reply['error'] = 'storage root is not configured';
            }

            return $reply;
        }

        $trimmedStorageRoot = rtrim($this->storageRoot, "/\\");
        if ($trimmedStorageRoot !== '' && is_link($trimmedStorageRoot)) {
            return ['error' => 'symlinks are not allowed in storage sync path'];
        }
        $realRoot = realpath($this->storageRoot);
        if ($realRoot === false || !is_dir($realRoot)) {
            return ['error' => 'storage root does not exist'];
        }

        $scopeBase = $realRoot . DIRECTORY_SEPARATOR . $scope;
        if (is_link($scopeBase)) {
            return ['error' => 'symlinks are not allowed in storage sync path'];
        }

        $targetPath = $scopeBase;
        if ($relPath !== '') {
            foreach (explode('/', $relPath) as $segment) {
                $targetPath .= DIRECTORY_SEPARATOR . $segment;
                if (is_link($targetPath)) {
                    return ['error' => 'symlinks are not allowed in storage sync path'];
                }
            }
        }

        if (file_exists($targetPath)) {
            $realScopeBase = realpath($scopeBase);
            $realTarget = realpath($targetPath);
            if (
                $realScopeBase === false
                || $realTarget === false
                || ($realTarget !== $realScopeBase && !str_starts_with($realTarget, $realScopeBase . DIRECTORY_SEPARATOR))
            ) {
                return ['error' => 'rel_path escapes confined storage root'];
            }
            $targetPath = $realTarget;
        }

        if ($requiredMarker !== null) {
            $markerDir = is_file($targetPath) ? dirname($targetPath) : $targetPath;
            $markerPath = $markerDir . DIRECTORY_SEPARATOR . $requiredMarker;
            if (is_link($markerPath)) {
                return ['error' => 'symlinks are not allowed in storage sync path'];
            }
            if (!is_file($markerPath)) {
                return [
                    'ok' => $direction === 'plan',
                    'scope' => $scope,
                    'direction' => $direction,
                    'ready' => false,
                    'checkpoint_id' => null,
                    'files_count' => 0,
                    'total_bytes' => 0,
                    'bytes_transferred' => 0,
                    'deduped_bytes' => 0,
                    'missing_marker' => $requiredMarker,
                    'provenance' => 'measured',
                ];
            }
        }

        if (!file_exists($targetPath)) {
            return [
                'ok' => true,
                'scope' => $scope,
                'direction' => $direction,
                'ready' => true,
                'checkpoint_id' => $checkpointId ?? ('chk-' . substr(hash('sha256', $scope . ':' . $relPath . ':empty'), 0, 16)),
                'files_count' => 0,
                'total_bytes' => 0,
                'bytes_transferred' => 0,
                'deduped_bytes' => 0,
                'provenance' => 'measured',
            ];
        }

        $files = [];
        try {
            $this->collectRegularFiles($targetPath, $targetPath, $files);
        } catch (InvalidArgumentException $e) {
            return ['error' => $e->getMessage()];
        }
        sort($files, SORT_STRING);

        $baseDir = is_file($targetPath) ? dirname($targetPath) : $targetPath;
        $manifest = [];
        $seenChunks = [];
        $totalBytes = 0;
        $dedupedBytes = 0;
        foreach ($files as $entry) {
            $absPath = $entry === '.' ? $targetPath : $baseDir . DIRECTORY_SEPARATOR . str_replace('/', DIRECTORY_SEPARATOR, $entry);
            $stream = @fopen($absPath, 'rb');
            if (!is_resource($stream)) {
                return ['error' => 'failed to read file in storage scope'];
            }
            $chunkHashes = [];
            $fileSize = 0;
            try {
                while (!feof($stream)) {
                    $chunk = fread($stream, self::STORAGE_CHUNK_SIZE);
                    if ($chunk === false) {
                        return ['error' => 'failed to read file in storage scope'];
                    }
                    if ($chunk === '') {
                        break;
                    }
                    $len = strlen($chunk);
                    $digest = hash('sha256', $chunk);
                    $chunkHashes[] = $digest;
                    $fileSize += $len;
                    $totalBytes += $len;
                    if (isset($seenChunks[$digest])) {
                        $dedupedBytes += $len;
                    } else {
                        $seenChunks[$digest] = true;
                    }
                }
            } finally {
                fclose($stream);
            }
            $manifest[] = ['path' => $entry === '.' ? basename($targetPath) : $entry, 'size' => $fileSize, 'chunks' => $chunkHashes];
        }

        $effectiveCheckpoint = $checkpointId ?? ('chk-' . substr(hash('sha256', (string) json_encode($manifest, JSON_UNESCAPED_SLASHES)), 0, 16));

        return [
            'ok' => true,
            'scope' => $scope,
            'direction' => $direction,
            'ready' => true,
            'checkpoint_id' => $effectiveCheckpoint,
            'files_count' => count($manifest),
            'total_bytes' => $totalBytes,
            'bytes_transferred' => 0,
            'deduped_bytes' => $dedupedBytes,
            'provenance' => 'measured',
        ];
    }

    /**
     * @param list<string> $files
     */
    private function collectRegularFiles(string $rootPath, string $currentPath, array &$files): void
    {
        if (is_link($currentPath)) {
            throw new InvalidArgumentException('symlinks are not allowed in storage sync path');
        }
        if (is_file($currentPath)) {
            if ($currentPath === $rootPath) {
                $files[] = '.';
            } else {
                $rel = ltrim(str_replace(DIRECTORY_SEPARATOR, '/', substr($currentPath, strlen($rootPath))), '/');
                $files[] = $rel;
            }

            return;
        }
        if (!is_dir($currentPath)) {
            return;
        }
        $entries = @scandir($currentPath);
        if (!is_array($entries)) {
            throw new InvalidArgumentException('failed to scan storage scope directory');
        }
        foreach ($entries as $entry) {
            if ($entry === '.' || $entry === '..') {
                continue;
            }
            $child = $currentPath . DIRECTORY_SEPARATOR . $entry;
            if (is_link($child)) {
                throw new InvalidArgumentException('symlinks are not allowed in storage sync path');
            }
            if (is_dir($child)) {
                $this->collectRegularFiles($rootPath, $child, $files);
            } elseif (is_file($child)) {
                $rel = ltrim(str_replace(DIRECTORY_SEPARATOR, '/', substr($child, strlen($rootPath))), '/');
                $files[] = $rel;
            }
        }
    }

    /**
     * Allowlisted remote DM build delegation (`bsm.build.delegate`).
     * Validates `project`, `target`, optional `peer`, and `artifacts_scope` (`builds` only).
     * Rejects arbitrary commands, flags, args, paths, or env overrides.
     *
     * @return PromiseInterface<Frame>
     */
    public function buildDelegateIpc(Frame $request): PromiseInterface
    {
        try {
            $validated = self::validateBuildDelegate($request->header);
        } catch (InvalidArgumentException $e) {
            return resolve(new Frame(['error' => $e->getMessage()]));
        }

        $peerId = self::resolveTargetPeer($request->header);
        if ($peerId !== null && $peerId !== '' && $peerId !== $this->node->identity->peerId) {
            if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1 || str_contains($peerId, '..')) {
                return resolve(new Frame(['error' => 'invalid peer id']));
            }
            $peer = $this->node->trustStore->get($peerId);
            if ($peer === null || $peer->revoked || $peer->isExpired()) {
                return resolve(new Frame(['error' => 'peer is not trusted or has been revoked']));
            }
            $endpoints = $this->currentEndpoints();
            if (!isset($endpoints[$peerId])) {
                return resolve(new Frame(['error' => 'no endpoint configured for peer ' . $peerId]));
            }
            $timeoutMs = is_int($request->header['timeout_ms'] ?? null)
                ? max(1000, min(300_000, $request->header['timeout_ms']))
                : 30_000;

            $client = new TcpTransportClient(
                'tcp://' . $endpoints[$peerId],
                $this->node->identity,
                $this->node->trustStore,
                $timeoutMs / 1000.0,
                $this->node->loop,
            );

            return $client->sendFrame(new Frame([
                'op' => 'bsm.build.delegate',
                'project' => $validated['project'],
                'target' => $validated['target'],
                'artifacts_scope' => 'builds',
                'timeout_ms' => $timeoutMs,
            ]))->then(
                function (Frame $reply) use ($peerId): Frame {
                    $this->lastSeen[$peerId] = time();
                    if (($reply->header['ok'] ?? true) === false && !isset($reply->header['error']) && is_string($reply->header['error_summary'] ?? null)) {
                        $header = $reply->header;
                        $header['error'] = $header['error_summary'];

                        return new Frame($header, $reply->payload);
                    }

                    return $reply;
                },
                static fn (Throwable $e): Frame => new Frame([
                    'ok' => false,
                    'timed_out' => str_contains(strtolower($e->getMessage()), 'timed out'),
                    'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
                ]),
            );
        }

        return resolve(new Frame($this->executeBuildDelegate($validated, $this->node->identity->peerId)));
    }

    /**
     * Inbound R3 network handler for `bsm.build.delegate` (scope: `control`).
     */
    public function buildDelegateNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Control, $peer->grantedScopes, true)) {
            return new Frame(['error' => 'missing control scope']);
        }
        $this->lastSeen[$remotePeerId] = time();

        try {
            $validated = self::validateBuildDelegate($frame->header);
        } catch (InvalidArgumentException $e) {
            return new Frame(['error' => $e->getMessage()]);
        }

        $result = $this->executeBuildDelegate($validated, $remotePeerId);
        if (($result['ok'] ?? true) === false && isset($result['job_id']) && isset($result['error'])) {
            // TcpTransportClient rejects frames containing 'error' and would drop job_id.
            $result['error_summary'] ??= self::sanitizeBuildError((string) $result['error']) ?? (string) $result['error'];
            unset($result['error']);
        }

        return new Frame($result);
    }

    /**
     * @param array<string, mixed> $header
     * @return array{project: string, target: string, artifacts_scope: string}
     */
    private static function validateBuildDelegate(array $header): array
    {
        foreach (array_keys($header) as $key) {
            if (is_string($key) && in_array(strtolower($key), self::BUILD_FORBIDDEN_KEYS, true)) {
                throw new InvalidArgumentException('arbitrary commands, flags, or paths are not allowed in bsm.build.delegate');
            }
        }
        $project = $header['project'] ?? null;
        if (!is_string($project) || preg_match(self::BUILD_ID_PATTERN, $project) !== 1 || str_contains($project, '..')) {
            throw new InvalidArgumentException('invalid project');
        }
        $target = $header['target'] ?? null;
        if (!is_string($target) || preg_match(self::BUILD_ID_PATTERN, $target) !== 1 || str_contains($target, '..')) {
            throw new InvalidArgumentException('invalid target');
        }
        $artifactsScope = $header['artifacts_scope'] ?? 'builds';
        if ($artifactsScope !== 'builds') {
            throw new InvalidArgumentException('artifacts_scope must be builds');
        }

        return [
            'project' => $project,
            'target' => $target,
            'artifacts_scope' => 'builds',
        ];
    }

    /**
     * @param array{project: string, target: string, artifacts_scope: string} $validated
     * @return array<string, mixed>
     */
    private function executeBuildDelegate(array $validated, string $sourcePeerId): array
    {
        $jobId = 'bld-' . bin2hex(random_bytes(8));
        if ($this->buildDelegateHandler !== null) {
            try {
                $raw = ($this->buildDelegateHandler)([
                    'job_id' => $jobId,
                    'project' => $validated['project'],
                    'target' => $validated['target'],
                    'artifacts_scope' => 'builds',
                    'source_peer_id' => $sourcePeerId,
                ]);
            } catch (Throwable $e) {
                $err = PrivacySanitizer::sanitizeString($e->getMessage());
                $errorSummary = self::sanitizeBuildError($err);
                $this->recordBuildJob(
                    jobId: $jobId,
                    project: $validated['project'],
                    target: $validated['target'],
                    sourcePeerId: $sourcePeerId,
                    state: 'failed',
                    provenance: 'untested',
                    errorSummary: $err,
                    logs: ['Build handler failed: ' . $err],
                );

                return [
                    'ok' => false,
                    'job_id' => $jobId,
                    'project' => $validated['project'],
                    'target' => $validated['target'],
                    'status' => 'failed',
                    'artifacts_scope' => 'builds',
                    'provenance' => 'untested',
                    'error' => $err,
                    'error_summary' => $errorSummary ?? $err,
                ];
            }
            if (!is_array($raw)) {
                return ['error' => 'invalid build delegate handler result'];
            }
            $returnedJobId = $raw['job_id'] ?? $jobId;
            if (!is_string($returnedJobId) || $returnedJobId === '.' || str_contains($returnedJobId, '..') || preg_match(self::JOB_ID_PATTERN, $returnedJobId) !== 1) {
                $returnedJobId = $jobId;
            }
            $ok = (bool) ($raw['ok'] ?? false);
            if (!$ok) {
                $status = 'failed';
            } else {
                $status = $raw['status'] ?? 'completed';
                if ($status !== 'queued' && $status !== 'completed') {
                    $status = 'completed';
                }
            }
            $provenance = is_string($raw['provenance'] ?? null) && in_array($raw['provenance'], self::ALLOWED_PROVENANCES, true)
                ? $raw['provenance']
                : 'untested';
            $errorSummary = is_string($raw['error'] ?? null) && $raw['error'] !== ''
                ? self::sanitizeBuildError($raw['error'])
                : null;
            $jobState = $ok
                ? ($status === 'completed' ? 'succeeded' : 'queued')
                : 'failed';
            $logs = [];
            if (is_array($raw['logs'] ?? null)) {
                foreach ($raw['logs'] as $line) {
                    if (is_string($line)) {
                        $clean = self::sanitizeBuildLogLine($line);
                        if ($clean !== '') {
                            $logs[] = $clean;
                        }
                    }
                }
            }
            if ($logs === []) {
                $logs[] = $jobState === 'succeeded'
                    ? "Build completed: {$validated['project']} ({$validated['target']})"
                    : ($jobState === 'failed'
                        ? 'Build failed: ' . ($errorSummary ?? 'handler returned failure')
                        : "Queued build: {$validated['project']} ({$validated['target']})");
            }
            try {
                $this->recordBuildJob(
                    jobId: $returnedJobId,
                    project: $validated['project'],
                    target: $validated['target'],
                    sourcePeerId: $sourcePeerId,
                    state: $jobState,
                    provenance: $provenance,
                    errorSummary: $errorSummary,
                    logs: $logs,
                );
            } catch (InvalidArgumentException $e) {
                return ['ok' => false, 'error' => $e->getMessage()];
            }
            $result = [
                'ok' => $ok,
                'job_id' => $returnedJobId,
                'project' => $validated['project'],
                'target' => $validated['target'],
                'status' => $status,
                'artifacts_scope' => 'builds',
                'provenance' => $provenance,
            ];
            if ($errorSummary !== null) {
                $result['error'] = $errorSummary;
                $result['error_summary'] = $errorSummary;
            }

            return $result;
        }

        $this->recordBuildJob(
            jobId: $jobId,
            project: $validated['project'],
            target: $validated['target'],
            sourcePeerId: $sourcePeerId,
            state: 'queued',
            provenance: 'untested',
            errorSummary: null,
            logs: ["Queued build: {$validated['project']} ({$validated['target']})"],
        );

        return [
            'ok' => true,
            'job_id' => $jobId,
            'project' => $validated['project'],
            'target' => $validated['target'],
            'status' => 'queued',
            'artifacts_scope' => 'builds',
            'provenance' => 'untested',
        ];
    }

    /**
     * Local or remote build job status lookup (`bsm.build.status`).
     *
     * @return PromiseInterface<Frame>
     */
    public function buildStatusIpc(Frame $request): PromiseInterface
    {
        try {
            $jobId = self::validateJobId($request->header['job_id'] ?? null);
        } catch (InvalidArgumentException $e) {
            return resolve(new Frame(['ok' => false, 'error' => $e->getMessage()]));
        }

        $peerId = self::resolveTargetPeer($request->header);
        if ($peerId !== null && $peerId !== '' && $peerId !== $this->node->identity->peerId) {
            return $this->forwardBuildPeerRequest($peerId, [
                'op' => 'bsm.build.status',
                'job_id' => $jobId,
            ], $request->header['timeout_ms'] ?? null);
        }

        return resolve(new Frame($this->executeBuildStatus($jobId)));
    }

    /**
     * Inbound R3 network handler for `bsm.build.status` (scope: `observe`).
     */
    public function buildStatusNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['ok' => false, 'error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Observe, $peer->grantedScopes, true)) {
            return new Frame(['ok' => false, 'error' => 'missing observe scope']);
        }
        $this->lastSeen[$remotePeerId] = time();

        try {
            $jobId = self::validateJobId($frame->header['job_id'] ?? null);
        } catch (InvalidArgumentException $e) {
            return new Frame(['ok' => false, 'error' => $e->getMessage()]);
        }

        return new Frame($this->executeBuildStatus($jobId));
    }

    /**
     * Local or remote bounded build job logs lookup (`bsm.build.logs`).
     *
     * @return PromiseInterface<Frame>
     */
    public function buildLogsIpc(Frame $request): PromiseInterface
    {
        try {
            $jobId = self::validateJobId($request->header['job_id'] ?? null);
            $limit = self::validateBuildLogLimit($request->header['limit'] ?? null);
        } catch (InvalidArgumentException $e) {
            return resolve(new Frame(['ok' => false, 'error' => $e->getMessage()]));
        }

        $peerId = self::resolveTargetPeer($request->header);
        if ($peerId !== null && $peerId !== '' && $peerId !== $this->node->identity->peerId) {
            return $this->forwardBuildPeerRequest($peerId, [
                'op' => 'bsm.build.logs',
                'job_id' => $jobId,
                'limit' => $limit,
            ], $request->header['timeout_ms'] ?? null);
        }

        return resolve(new Frame($this->executeBuildLogs($jobId, $limit)));
    }

    /**
     * Inbound R3 network handler for `bsm.build.logs` (scope: `observe`).
     */
    public function buildLogsNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['ok' => false, 'error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Observe, $peer->grantedScopes, true)) {
            return new Frame(['ok' => false, 'error' => 'missing observe scope']);
        }
        $this->lastSeen[$remotePeerId] = time();

        try {
            $jobId = self::validateJobId($frame->header['job_id'] ?? null);
            $limit = self::validateBuildLogLimit($frame->header['limit'] ?? null);
        } catch (InvalidArgumentException $e) {
            return new Frame(['ok' => false, 'error' => $e->getMessage()]);
        }

        return new Frame($this->executeBuildLogs($jobId, $limit));
    }

    /**
     * Local or remote build job cancellation (`bsm.build.cancel`).
     *
     * @return PromiseInterface<Frame>
     */
    public function buildCancelIpc(Frame $request): PromiseInterface
    {
        try {
            $jobId = self::validateJobId($request->header['job_id'] ?? null);
        } catch (InvalidArgumentException $e) {
            return resolve(new Frame(['ok' => false, 'error' => $e->getMessage()]));
        }

        $peerId = self::resolveTargetPeer($request->header);
        if ($peerId !== null && $peerId !== '' && $peerId !== $this->node->identity->peerId) {
            return $this->forwardBuildPeerRequest($peerId, [
                'op' => 'bsm.build.cancel',
                'job_id' => $jobId,
            ], $request->header['timeout_ms'] ?? null);
        }

        return resolve(new Frame($this->executeBuildCancel($jobId)));
    }

    /**
     * Inbound R3 network handler for `bsm.build.cancel` (scope: `control`).
     */
    public function buildCancelNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['ok' => false, 'error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Control, $peer->grantedScopes, true)) {
            return new Frame(['ok' => false, 'error' => 'missing control scope']);
        }
        $this->lastSeen[$remotePeerId] = time();

        try {
            $jobId = self::validateJobId($frame->header['job_id'] ?? null);
        } catch (InvalidArgumentException $e) {
            return new Frame(['ok' => false, 'error' => $e->getMessage()]);
        }

        return new Frame($this->executeBuildCancel($jobId));
    }

    /**
     * @param array<string, mixed> $wireHeader
     * @return PromiseInterface<Frame>
     */
    private function forwardBuildPeerRequest(mixed $peerId, array $wireHeader, mixed $rawTimeoutMs): PromiseInterface
    {
        if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1 || str_contains($peerId, '..')) {
            return resolve(new Frame(['ok' => false, 'error' => 'invalid peer id']));
        }
        $peer = $this->node->trustStore->get($peerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return resolve(new Frame(['ok' => false, 'error' => 'peer is not trusted or has been revoked']));
        }
        $endpoints = $this->currentEndpoints();
        if (!isset($endpoints[$peerId])) {
            return resolve(new Frame(['ok' => false, 'error' => 'no endpoint configured for peer ' . $peerId]));
        }
        $timeoutMs = is_int($rawTimeoutMs) ? max(1000, min(30_000, $rawTimeoutMs)) : 5_000;

        $client = new TcpTransportClient(
            'tcp://' . $endpoints[$peerId],
            $this->node->identity,
            $this->node->trustStore,
            $timeoutMs / 1000.0,
            $this->node->loop,
        );

        return $client->sendFrame(new Frame($wireHeader))->then(
            function (Frame $reply) use ($peerId): Frame {
                $this->lastSeen[$peerId] = time();

                return $reply;
            },
            static fn (Throwable $e): Frame => new Frame([
                'ok' => false,
                'timed_out' => str_contains(strtolower($e->getMessage()), 'timed out'),
                'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
            ]),
        );
    }

    private function resolveJobManager(): ?object
    {
        if (!class_exists(self::JOB_MANAGER_CLASS) || !method_exists($this->node, 'jobManager')) {
            return null;
        }
        $manager = $this->node->jobManager();

        return is_object($manager) && is_a($manager, self::JOB_MANAGER_CLASS) ? $manager : null;
    }

    /**
     * @param list<string> $logs
     */
    private function recordBuildJob(
        string $jobId,
        string $project,
        string $target,
        string $sourcePeerId,
        string $state,
        string $provenance,
        ?string $errorSummary,
        array $logs,
    ): void {
        $now = time();
        $cleanLogs = [];
        foreach ($logs as $line) {
            $clean = self::sanitizeBuildLogLine($line);
            if ($clean !== '') {
                $cleanLogs[] = $clean;
            }
        }
        $cleanError = $errorSummary !== null ? self::sanitizeBuildError($errorSummary) : null;
        $safeState = in_array($state, self::BUILD_ALL_STATES, true) ? $state : 'queued';
        $safeProv = in_array($provenance, self::ALLOWED_PROVENANCES, true) ? $provenance : 'untested';

        $manager = $this->resolveJobManager();
        if ($manager !== null) {
            if ($manager->status($jobId) !== null) {
                throw new InvalidArgumentException('build job_id already exists');
            }
            $workloadId = substr("bsm.build:{$project}:{$target}", 0, 128);
            $manager->submit(
                workloadId: $workloadId,
                params: [
                    'project' => $project,
                    'target' => $target,
                    'artifacts_scope' => 'builds',
                ],
                jobId: $jobId,
                submittedByPeer: $sourcePeerId,
                initialLog: $cleanLogs[0] ?? null,
                provenance: $safeProv,
                nowUnix: $now,
            );
            for ($i = 1, $n = count($cleanLogs); $i < $n; $i++) {
                $manager->appendLog($jobId, $cleanLogs[$i], $safeState === 'failed' ? 'error' : 'info', $now);
            }
            if ($safeState === 'succeeded') {
                $manager->complete($jobId, ['project' => $project, 'target' => $target, 'artifacts_scope' => 'builds'], $now);
            } elseif ($safeState === 'failed') {
                $manager->fail($jobId, $cleanError ?? 'build failed', $now);
            } elseif ($safeState === 'running') {
                $manager->start($jobId, $this->node->identity->peerId, $now);
            } elseif ($safeState === 'canceled') {
                $manager->cancel($jobId, $cleanError ?? 'canceled', $now);
            }

            return;
        }

        if (isset($this->queuedBuildJobs[$jobId])) {
            throw new InvalidArgumentException('build job_id already exists');
        }
        $this->pruneQueuedBuildJobs();
        $dropped = 0;
        if (count($cleanLogs) > self::MAX_BUILD_LOG_LINES) {
            $dropped = count($cleanLogs) - self::MAX_BUILD_LOG_LINES;
            $cleanLogs = array_slice($cleanLogs, -self::MAX_BUILD_LOG_LINES);
        }
        $this->queuedBuildJobs[$jobId] = [
            'job_id' => $jobId,
            'project' => $project,
            'target' => $target,
            'state' => $safeState,
            'artifacts_scope' => 'builds',
            'source_peer_id' => $sourcePeerId,
            'updated_at_unix' => $now,
            'error_summary' => $cleanError,
            'logs' => $cleanLogs,
            'logs_dropped' => $dropped,
            'provenance' => $safeProv,
        ];
    }

    /**
     * @return array<string, mixed>
     */
    private function executeBuildStatus(string $jobId): array
    {
        $manager = $this->resolveJobManager();
        if ($manager !== null) {
            $summary = $manager->status($jobId);
            if (!is_array($summary) || !self::isBuildJobSummary($summary)) {
                return ['ok' => false, 'job_id' => $jobId, 'error' => 'unknown build job_id'];
            }
            $params = is_array($summary['params'] ?? null) ? $summary['params'] : [];
            $state = is_string($summary['state'] ?? null) && in_array($summary['state'], self::BUILD_ALL_STATES, true)
                ? $summary['state']
                : 'queued';
            $prov = is_string($summary['provenance'] ?? null) && in_array($summary['provenance'], self::ALLOWED_PROVENANCES, true)
                ? $summary['provenance']
                : 'untested';
            $reply = [
                'ok' => true,
                'job_id' => (string) $summary['job_id'],
                'project' => (string) $params['project'],
                'target' => (string) $params['target'],
                'state' => $state,
                'artifacts_scope' => 'builds',
                'updated_at_unix' => is_int($summary['updated_at_unix'] ?? null) ? $summary['updated_at_unix'] : time(),
                'provenance' => $prov,
            ];
            $errorSummary = is_string($summary['error'] ?? null) ? self::sanitizeBuildError($summary['error']) : null;
            if ($errorSummary !== null) {
                $reply['error_summary'] = $errorSummary;
            }

            return $reply;
        }

        if (!isset($this->queuedBuildJobs[$jobId])) {
            return ['ok' => false, 'job_id' => $jobId, 'error' => 'unknown build job_id'];
        }
        $job = $this->queuedBuildJobs[$jobId];
        $reply = [
            'ok' => true,
            'job_id' => $job['job_id'],
            'project' => $job['project'],
            'target' => $job['target'],
            'state' => $job['state'],
            'artifacts_scope' => 'builds',
            'updated_at_unix' => $job['updated_at_unix'],
            'provenance' => $job['provenance'],
        ];
        if ($job['error_summary'] !== null) {
            $reply['error_summary'] = $job['error_summary'];
        }

        return $reply;
    }

    /**
     * @return array<string, mixed>
     */
    private function executeBuildLogs(string $jobId, int $limit): array
    {
        $manager = $this->resolveJobManager();
        if ($manager !== null) {
            $summary = $manager->status($jobId);
            if (!is_array($summary) || !self::isBuildJobSummary($summary)) {
                return ['ok' => false, 'job_id' => $jobId, 'error' => 'unknown build job_id'];
            }
            $logCount = is_int($summary['log_count'] ?? null) && $summary['log_count'] >= 0 ? $summary['log_count'] : 0;
            $offset = max(0, $logCount - $limit);
            $rawLogs = $manager->logs($jobId, $limit, $offset);
            $lines = [];
            foreach (is_array($rawLogs['lines'] ?? null) ? $rawLogs['lines'] : [] as $entry) {
                if (is_array($entry) && is_string($entry['message'] ?? null)) {
                    $lines[] = self::sanitizeBuildLogLine($entry['message']);
                } elseif (is_string($entry)) {
                    $lines[] = self::sanitizeBuildLogLine($entry);
                }
            }
            $retained = is_int($rawLogs['total_retained'] ?? null) ? $rawLogs['total_retained'] : count($lines);
            $dropped = is_int($rawLogs['dropped_count'] ?? null) ? $rawLogs['dropped_count'] : 0;
            $state = is_string($rawLogs['state'] ?? null) && in_array($rawLogs['state'], self::BUILD_ALL_STATES, true)
                ? $rawLogs['state']
                : 'queued';

            return [
                'ok' => true,
                'job_id' => $jobId,
                'state' => $state,
                'lines' => $lines,
                'truncated' => $dropped > 0 || $retained > count($lines),
            ];
        }

        if (!isset($this->queuedBuildJobs[$jobId])) {
            return ['ok' => false, 'job_id' => $jobId, 'error' => 'unknown build job_id'];
        }
        $job = $this->queuedBuildJobs[$jobId];
        $all = $job['logs'];
        $slice = count($all) > $limit ? array_slice($all, -$limit) : $all;
        $lines = array_map(static fn (string $line): string => self::sanitizeBuildLogLine($line), $slice);

        return [
            'ok' => true,
            'job_id' => $jobId,
            'state' => $job['state'],
            'lines' => $lines,
            'truncated' => $job['logs_dropped'] > 0 || count($all) > count($lines),
        ];
    }

    /**
     * @return array<string, mixed>
     */
    private function executeBuildCancel(string $jobId): array
    {
        $manager = $this->resolveJobManager();
        if ($manager !== null) {
            $summary = $manager->status($jobId);
            if (!is_array($summary) || !self::isBuildJobSummary($summary)) {
                return ['ok' => false, 'job_id' => $jobId, 'error' => 'unknown build job_id'];
            }
            $result = $manager->cancel($jobId, 'canceled', time());
            $state = is_string($result['state'] ?? null) && in_array($result['state'], self::BUILD_ALL_STATES, true)
                ? $result['state']
                : 'canceled';
            $canceled = !((bool) ($result['already_terminal'] ?? false));

            return [
                'ok' => true,
                'job_id' => $jobId,
                'state' => $state,
                'canceled' => $canceled,
            ];
        }

        if (!isset($this->queuedBuildJobs[$jobId])) {
            return ['ok' => false, 'job_id' => $jobId, 'error' => 'unknown build job_id'];
        }
        $job = &$this->queuedBuildJobs[$jobId];
        if (in_array($job['state'], self::BUILD_TERMINAL_STATES, true)) {
            return [
                'ok' => true,
                'job_id' => $jobId,
                'state' => $job['state'],
                'canceled' => false,
            ];
        }
        $job['state'] = 'canceled';
        $job['updated_at_unix'] = time();
        $job['logs'][] = 'Canceled: canceled';
        while (count($job['logs']) > self::MAX_BUILD_LOG_LINES) {
            array_shift($job['logs']);
            $job['logs_dropped']++;
        }

        return [
            'ok' => true,
            'job_id' => $jobId,
            'state' => 'canceled',
            'canceled' => true,
        ];
    }

    /**
     * @param array<string, mixed> $summary
     */
    private static function isBuildJobSummary(array $summary): bool
    {
        $params = $summary['params'] ?? null;

        return is_array($params)
            && ($params['artifacts_scope'] ?? null) === 'builds'
            && is_string($params['project'] ?? null)
            && is_string($params['target'] ?? null);
    }

    private function pruneQueuedBuildJobs(): void
    {
        while (count($this->queuedBuildJobs) >= self::MAX_QUEUED_BUILDS) {
            $dropId = null;
            foreach ($this->queuedBuildJobs as $id => $entry) {
                if (in_array($entry['state'], self::BUILD_TERMINAL_STATES, true)) {
                    $dropId = $id;
                    break;
                }
            }
            if ($dropId === null) {
                $dropId = array_key_first($this->queuedBuildJobs);
            }
            if ($dropId === null) {
                break;
            }
            unset($this->queuedBuildJobs[$dropId]);
        }
    }

    private static function validateJobId(mixed $raw): string
    {
        if (!is_string($raw) || $raw === '.' || str_contains($raw, '..') || preg_match(self::JOB_ID_PATTERN, $raw) !== 1) {
            throw new InvalidArgumentException('invalid job_id');
        }

        return $raw;
    }

    private static function validateBuildLogLimit(mixed $raw): int
    {
        if ($raw === null) {
            return self::DEFAULT_BUILD_LOG_LIMIT;
        }
        if (!is_int($raw)) {
            throw new InvalidArgumentException('limit must be an integer');
        }

        return max(1, min(self::MAX_BUILD_LOG_LINES, $raw));
    }

    private static function sanitizeBuildLogLine(string $line): string
    {
        $sanitized = PrivacySanitizer::sanitizeString($line);
        $stripped = preg_replace('/[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]/', '', $sanitized);
        if (!is_string($stripped)) {
            return '';
        }
        $singleLine = trim(str_replace(["\r\n", "\r", "\n"], ' ', $stripped));

        return substr($singleLine, 0, self::MAX_BUILD_LOG_LINE_BYTES);
    }

    private static function sanitizeBuildError(string $error): ?string
    {
        $sanitized = PrivacySanitizer::sanitizeString($error);
        $normalized = str_replace(["\r\n", "\r", "\n"], ' ', $sanitized);
        $stripped = preg_replace('/[\x00-\x1f\x7f]/', '', $normalized);
        if (!is_string($stripped)) {
            return null;
        }
        $trimmed = trim((string) preg_replace('/\s+/', ' ', $stripped));
        if ($trimmed === '') {
            return null;
        }

        return substr($trimmed, 0, 256);
    }

    /**
     * Allowlisted sidecar delegation (`bsm.delegate`).
     * Forwards `ai.translate`, `edge.translate`, `render.view`, or `audio.tts_synthesize` to a
     * configured local handler or capable peer, failing fast with `no_capable_peer: true` when none exists.
     *
     * @return PromiseInterface<Frame>
     */
    public function delegateIpc(Frame $request): PromiseInterface
    {
        try {
            $validated = self::validateDelegatedRequest($request->header);
        } catch (InvalidArgumentException $e) {
            return resolve(new Frame(['error' => $e->getMessage()]));
        }

        $targetOp = $validated['target_op'];
        $args = $validated['args'];
        $requiredFeatures = $validated['required_features'];
        $timeoutMs = is_int($request->header['timeout_ms'] ?? null)
            ? max(1000, min(300_000, $request->header['timeout_ms']))
            : 15_000;

        $explicitPeer = self::resolveTargetPeer($request->header);
        if ($explicitPeer !== null && $explicitPeer !== '') {
            if (!is_string($explicitPeer) || preg_match(self::PEER_ID_PATTERN, $explicitPeer) !== 1 || str_contains($explicitPeer, '..')) {
                return resolve(new Frame(['error' => 'invalid peer id']));
            }
            if ($explicitPeer === $this->node->identity->peerId) {
                if ($this->sidecarDelegateHandler === null || !$this->localSatisfiesFeatures($requiredFeatures)) {
                    return resolve(new Frame([
                        'ok' => false,
                        'no_capable_peer' => true,
                        'error' => 'no capable local handler available for ' . $targetOp,
                    ]));
                }

                return resolve($this->invokeLocalSidecarDelegate($targetOp, $args, $request->payload));
            }
            $peer = $this->node->trustStore->get($explicitPeer);
            if ($peer === null || $peer->revoked || $peer->isExpired()) {
                return resolve(new Frame(['error' => 'peer is not trusted or has been revoked']));
            }
            $endpoints = $this->currentEndpoints();
            if (!isset($endpoints[$explicitPeer])) {
                return resolve(new Frame(['error' => 'no endpoint configured for peer ' . $explicitPeer]));
            }

            return $this->forwardDelegatedOp($explicitPeer, $endpoints[$explicitPeer], $targetOp, $args, $requiredFeatures, $timeoutMs, $request->payload);
        }

        if ($this->sidecarDelegateHandler !== null && $this->localSatisfiesFeatures($requiredFeatures)) {
            return resolve($this->invokeLocalSidecarDelegate($targetOp, $args, $request->payload));
        }

        $capablePeer = $this->findCapablePeer($requiredFeatures);
        if ($capablePeer === null) {
            return resolve(new Frame([
                'ok' => false,
                'no_capable_peer' => true,
                'error' => 'no capable peer available for ' . $targetOp,
            ]));
        }

        $endpoints = $this->currentEndpoints();

        return $this->forwardDelegatedOp($capablePeer, $endpoints[$capablePeer], $targetOp, $args, $requiredFeatures, $timeoutMs, $request->payload);
    }

    /**
     * Inbound R3 network handler for `bsm.delegate` (scope: `control`).
     * Never re-forwards to another peer.
     */
    public function delegateNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Control, $peer->grantedScopes, true)) {
            return new Frame(['error' => 'missing control scope']);
        }
        $this->lastSeen[$remotePeerId] = time();

        try {
            $validated = self::validateDelegatedRequest($frame->header);
        } catch (InvalidArgumentException $e) {
            return new Frame(['error' => $e->getMessage()]);
        }

        if ($this->sidecarDelegateHandler === null || !$this->localSatisfiesFeatures($validated['required_features'])) {
            return new Frame([
                'ok' => false,
                'no_capable_peer' => true,
                'error' => 'no capable local handler available for ' . $validated['target_op'],
            ]);
        }

        return $this->invokeLocalSidecarDelegate($validated['target_op'], $validated['args'], $frame->payload);
    }

    /**
     * @param array<string, mixed> $header
     * @return array{target_op: string, args: array<string, mixed>, required_features: list<string>}
     */
    private static function validateDelegatedRequest(array $header): array
    {
        $targetOp = $header['target_op'] ?? $header['delegated_op'] ?? null;
        if (!is_string($targetOp) || !in_array($targetOp, self::ALLOWED_DELEGATED_OPS, true)) {
            throw new InvalidArgumentException('unsupported or forbidden delegated op');
        }

        $rawArgs = $header['args'] ?? [];
        if (!is_array($rawArgs)) {
            throw new InvalidArgumentException('args must be an object');
        }
        foreach (array_keys($rawArgs) as $key) {
            if (is_string($key) && in_array(strtolower($key), self::DELEGATED_FORBIDDEN_KEYS, true)) {
                throw new InvalidArgumentException('forbidden key in delegated args: ' . $key);
            }
        }

        $requiredFeatures = [];
        $rawFeatures = $header['required_features'] ?? [];
        if (!is_array($rawFeatures)) {
            throw new InvalidArgumentException('required_features must be an array');
        }
        if (count($rawFeatures) > self::MAX_DELEGATED_FEATURES) {
            throw new InvalidArgumentException('too many required_features');
        }
        foreach ($rawFeatures as $feature) {
            if (!is_string($feature) || preg_match(self::FEATURE_PATTERN, $feature) !== 1 || str_contains($feature, '..')) {
                throw new InvalidArgumentException('invalid required_features entry');
            }
            if (!in_array($feature, $requiredFeatures, true)) {
                $requiredFeatures[] = $feature;
            }
        }

        return [
            'target_op' => $targetOp,
            'args' => $rawArgs,
            'required_features' => $requiredFeatures,
        ];
    }

    /**
     * @param array<string, mixed> $args
     */
    private function invokeLocalSidecarDelegate(string $targetOp, array $args, string $payload): Frame
    {
        try {
            $result = ($this->sidecarDelegateHandler)($targetOp, $args, $payload);
        } catch (Throwable $e) {
            return new Frame([
                'ok' => false,
                'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
            ]);
        }
        if ($result instanceof Frame) {
            return $result;
        }
        if (!is_array($result)) {
            return new Frame(['error' => 'invalid sidecar delegate handler result']);
        }
        $replyPayload = is_string($result['payload'] ?? null) ? $result['payload'] : '';
        unset($result['payload']);

        return new Frame($result, $replyPayload);
    }

    /**
     * @param array<string, mixed> $args
     * @param list<string> $requiredFeatures
     * @return PromiseInterface<Frame>
     */
    private function forwardDelegatedOp(
        string $peerId,
        string $endpoint,
        string $targetOp,
        array $args,
        array $requiredFeatures,
        int $timeoutMs,
        string $payload,
    ): PromiseInterface {
        $client = new TcpTransportClient(
            'tcp://' . $endpoint,
            $this->node->identity,
            $this->node->trustStore,
            $timeoutMs / 1000.0,
            $this->node->loop,
        );

        return $client->sendFrame(new Frame([
            'op' => 'bsm.delegate',
            'target_op' => $targetOp,
            'args' => $args,
            'required_features' => $requiredFeatures,
            'timeout_ms' => $timeoutMs,
        ], $payload))->then(
            function (Frame $reply) use ($peerId): Frame {
                $this->lastSeen[$peerId] = time();

                return $reply;
            },
            static fn (Throwable $e): Frame => new Frame([
                'ok' => false,
                'timed_out' => str_contains(strtolower($e->getMessage()), 'timed out'),
                'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
            ]),
        );
    }

    /**
     * @param list<string> $requiredFeatures
     */
    private function localSatisfiesFeatures(array $requiredFeatures): bool
    {
        if ($requiredFeatures === []) {
            return true;
        }
        $local = [];
        foreach ($this->state?->loadVerifiedFeatures() ?? [] as $feature) {
            if (is_string($feature)) {
                $clean = strtolower(trim($feature));
                if ($clean !== '') {
                    $local[$clean] = true;
                }
            }
        }
        foreach ($requiredFeatures as $req) {
            if (!isset($local[strtolower(trim($req))])) {
                return false;
            }
        }

        return true;
    }

    /**
     * @param list<string> $requiredFeatures
     */
    private function findCapablePeer(array $requiredFeatures): ?string
    {
        $endpoints = $this->currentEndpoints();
        $excluded = [];
        foreach ($this->node->peerDirectory->excludedPeerIds() as $pid) {
            $excluded[$pid] = true;
        }
        $normalizedRequired = array_map(static fn (string $f): string => strtolower(trim($f)), $requiredFeatures);

        $candidates = [];
        foreach ($this->node->peerDirectory->profiles() as $profile) {
            $peerId = $profile->peerId;
            if (isset($excluded[$peerId]) || !$profile->healthy || !isset($endpoints[$peerId])) {
                continue;
            }
            $peer = $this->node->trustStore->get($peerId);
            if ($peer === null || $peer->revoked || $peer->isExpired()) {
                continue;
            }
            if (!in_array(CapabilityScope::Control, $peer->grantedScopes, true)) {
                continue;
            }
            $peerFeatures = [];
            foreach ($profile->allFeatures() as $feature) {
                $peerFeatures[strtolower(trim($feature))] = true;
            }
            $matches = true;
            foreach ($normalizedRequired as $req) {
                if (!isset($peerFeatures[$req])) {
                    $matches = false;
                    break;
                }
            }
            if ($matches) {
                $candidates[] = $peerId;
            }
        }
        if ($candidates !== []) {
            sort($candidates, SORT_STRING);

            return $candidates[0];
        }
        if ($normalizedRequired !== []) {
            return null;
        }

        $fallback = [];
        foreach ($this->node->trustStore->all() as $peer) {
            if ($peer->revoked || $peer->isExpired() || !isset($endpoints[$peer->peerId])) {
                continue;
            }
            if (!in_array(CapabilityScope::Control, $peer->grantedScopes, true)) {
                continue;
            }
            $fallback[] = $peer->peerId;
        }
        sort($fallback, SORT_STRING);

        return $fallback[0] ?? null;
    }

    public function pairBegin(Frame $request): Frame
    {
        $scopes = self::parseScopes($request->header['scopes'] ?? null);
        $ttl = $request->header['ttl_seconds'] ?? 300;
        if (!is_int($ttl) || $ttl < 30 || $ttl > 3600) {
            return new Frame(['error' => 'ttl_seconds must be an integer between 30 and 3600']);
        }

        $token = PairingToken::generate($ttl);
        $norm = PairingToken::normalize($token->code);
        $this->pendingOffers[$norm] = [
            'token' => $token,
            'scopes' => $scopes,
            'expires_unix' => $token->expiresAtUnix,
        ];

        $header = [
            'ok' => true,
            'pairing_token' => $token->code,
            'expires_unix' => $token->expiresAtUnix,
            'scopes' => array_map(static fn (CapabilityScope $s): string => $s->value, $scopes),
        ];
        if ($this->node->networkAddress() !== null) {
            $header['address'] = $this->node->networkAddress();
        }

        return new Frame($header);
    }

    public function pairAccept(Frame $request): Frame
    {
        $rawToken = $request->header['pairing_token'] ?? null;
        if (!is_string($rawToken) || $rawToken === '' || strlen($rawToken) > 256 || preg_match('/[\s\x00-\x1f\x7f]/', $rawToken) === 1) {
            return new Frame(['error' => 'pairing_token must be 1 to 256 non-whitespace characters']);
        }
        $norm = PairingToken::normalize($rawToken);
        if (strlen($norm) < 8) {
            return new Frame(['error' => 'pairing_token is too short']);
        }
        if (isset($this->consumedTokens[$norm])) {
            return new Frame(['error' => 'pairing token already consumed']);
        }

        $requestedScopes = self::parseScopes($request->header['scopes'] ?? null);
        $address = $request->header['address'] ?? null;
        if ($address !== null) {
            if (!is_string($address) || $address === '' || strlen($address) > 256 || preg_match('/[\s\x00-\x1f\x7f]/', $address) === 1) {
                return new Frame(['error' => 'address must be a non-empty host:port without whitespace']);
            }
        }

        $effectiveScopes = $requestedScopes;
        if (isset($this->pendingOffers[$norm])) {
            $offer = $this->pendingOffers[$norm];
            unset($this->pendingOffers[$norm]);
            $this->consumedTokens[$norm] = true;
            if (!$offer['token']->verifyAndConsume($rawToken)) {
                return new Frame(['error' => 'pairing token expired or invalid']);
            }
            $offeredValues = array_map(static fn (CapabilityScope $s): string => $s->value, $offer['scopes']);
            $effectiveScopes = array_values(array_filter(
                $requestedScopes,
                static fn (CapabilityScope $s): bool => in_array($s->value, $offeredValues, true),
            ));
            if ($effectiveScopes === []) {
                return new Frame(['error' => 'requested scopes do not intersect offered scopes']);
            }
        }

        $pubB64 = $request->header['public_key_b64'] ?? null;
        if (!is_string($pubB64) || $pubB64 === '') {
            return new Frame(['error' => 'public_key_b64 is required to complete pairing']);
        }
        $pubKey = base64_decode($pubB64, true);
        if (!is_string($pubKey) || strlen($pubKey) !== SODIUM_CRYPTO_SIGN_PUBLICKEYBYTES) {
            return new Frame(['error' => 'invalid Ed25519 public_key_b64']);
        }

        $label = is_string($request->header['label'] ?? null) && trim($request->header['label']) !== ''
            ? substr(trim($request->header['label']), 0, 64)
            : 'paired-peer';

        $this->consumedTokens[$norm] = true;
        $peer = $this->node->trustStore->trust($pubKey, $label, $effectiveScopes);
        $this->state?->saveTrustStore($this->node->trustStore);
        if ($address !== null) {
            $this->endpoints[$peer->peerId] = $address;
            $this->state?->savePeerEndpoint($peer->peerId, $address);
        }

        $reply = [
            'ok' => true,
            'peer_id' => $peer->peerId,
            'label' => $peer->label,
            'scopes' => array_map(static fn (CapabilityScope $s): string => $s->value, $effectiveScopes),
        ];
        if ($address !== null) {
            $reply['address'] = $address;
        }

        return new Frame($reply);
    }

    public function revoke(Frame $request): Frame
    {
        $peerId = $request->header['peer_id'] ?? null;
        if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1) {
            return new Frame(['error' => 'invalid peer_id']);
        }

        $revoked = $this->node->trustStore->revoke($peerId);
        $this->state?->saveTrustStore($this->node->trustStore);
        unset($this->lastSeen[$peerId]);

        $remainingQueue = [];
        foreach ($this->queue as $item) {
            if (($item['peer_id'] ?? null) === $peerId) {
                $itemReqId = $item['request_id'] ?? null;
                if (is_string($itemReqId)) {
                    unset($this->queuedActions[$itemReqId]);
                }
                continue;
            }
            $remainingQueue[] = $item;
        }
        $this->queue = $remainingQueue;

        foreach (array_keys($this->queuedActions) as $reqId) {
            if ($this->queuedActions[$reqId] === $peerId) {
                unset($this->queuedActions[$reqId]);
            }
        }

        foreach (array_keys($this->pendingInvokes) as $reqId) {
            if (($this->pendingInvokes[$reqId]['peer_id'] ?? null) === $peerId) {
                $pending = $this->pendingInvokes[$reqId];
                unset($this->pendingInvokes[$reqId]);
                $this->node->loop->cancelTimer($pending['timer']);
                $pending['deferred']->resolve(new Frame([
                    'ok' => false,
                    'exit' => -1,
                    'timed_out' => false,
                    'error' => 'peer revoked',
                ]));
            }
        }

        foreach (array_keys($this->tunnelSpecs) as $key) {
            if ($this->tunnelSpecs[$key]['peer_id'] === $peerId) {
                $fwdId = $this->tunnelSpecs[$key]['forward_id'];
                if ($fwdId !== null) {
                    $this->tunnels->closeForward($fwdId);
                }
                unset($this->tunnelSpecs[$key]);
            }
        }

        return new Frame(['ok' => true, 'revoked' => $revoked, 'peer_id' => $peerId]);
    }

    public function estop(Frame $request): Frame
    {
        $reason = null;
        if (is_string($request->header['reason'] ?? null) && trim($request->header['reason']) !== '') {
            $reason = substr(trim($request->header['reason']), 0, 200);
        }

        $this->node->panicKill();
        $this->closeTunnelsAndQueues('emergency stop triggered', estop: true);

        $reply = ['ok' => true, 'emergency_stopped' => true];
        if ($reason !== null) {
            $reply['reason'] = $reason;
        }

        return new Frame($reply);
    }

    /**
     * Inbound R3 network handler for `bsm.estop` (scope: `lifecycle`).
     * Requires strict confirmation (`confirmed: true`) and a valid `receipt_id` matching MeshActionPolicy.ReceiptId.
     */
    public function estopNetwork(Frame $frame, string $remotePeerId): Frame
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return new Frame(['error' => 'untrusted peer']);
        }
        if (!in_array(CapabilityScope::Lifecycle, $peer->grantedScopes, true)) {
            return new Frame(['error' => 'missing lifecycle scope']);
        }
        $confirmed = ($frame->header['confirmed'] ?? false) === true;
        $receiptId = $frame->header['receipt_id'] ?? null;
        if (!$confirmed || !is_string($receiptId) || preg_match(self::RECEIPT_ID_PATTERN, $receiptId) !== 1) {
            return new Frame(['error' => 'bsm.estop requires confirmed: true and a valid receipt_id']);
        }
        $this->lastSeen[$remotePeerId] = time();

        return $this->estop($frame);
    }

    /**
     * @return PromiseInterface<Frame>
     */
    public function next(Frame $request): PromiseInterface
    {
        if ($this->queue !== []) {
            $item = array_shift($this->queue);

            return resolve(new Frame(['ok' => true, 'request' => $item]));
        }

        // Accept timeout_ms (canonical) with wait_ms fallback for rolling upgrades.
        $timeoutMs = $request->header['timeout_ms'] ?? $request->header['wait_ms'] ?? 25_000;
        if (!is_int($timeoutMs)) {
            return resolve(new Frame(['error' => 'timeout_ms must be an integer']));
        }
        $timeoutMs = max(100, min(60_000, $timeoutMs));

        /** @var Deferred<Frame> $deferred */
        $deferred = new Deferred();
        $timer = $this->node->loop->addTimer($timeoutMs / 1000.0, function () use ($deferred): void {
            foreach ($this->waiters as $index => $entry) {
                if ($entry['deferred'] === $deferred) {
                    unset($this->waiters[$index]);
                    $this->waiters = array_values($this->waiters);
                    $deferred->resolve(new Frame(['ok' => true, 'request' => null]));
                    break;
                }
            }
        });
        $this->waiters[] = ['deferred' => $deferred, 'timer' => $timer];

        return $deferred->promise();
    }

    public function reply(Frame $request): Frame
    {
        $requestId = $request->header['request_id'] ?? null;
        if (!is_string($requestId) || preg_match(self::REQUEST_ID_PATTERN, $requestId) !== 1) {
            return new Frame(['error' => 'invalid request_id']);
        }
        if (isset($this->queuedActions[$requestId])) {
            unset($this->queuedActions[$requestId]);

            return new Frame(['ok' => true, 'request_id' => $requestId]);
        }
        if (!isset($this->pendingInvokes[$requestId])) {
            return new Frame(['error' => 'unknown or expired request_id']);
        }

        $pending = $this->pendingInvokes[$requestId];
        unset($this->pendingInvokes[$requestId]);
        $this->node->loop->cancelTimer($pending['timer']);

        $ok = (bool) ($request->header['ok'] ?? false);
        $header = [
            'ok' => $ok,
            'exit' => is_int($request->header['exit'] ?? null) ? $request->header['exit'] : -1,
            'timed_out' => (bool) ($request->header['timed_out'] ?? false),
        ];
        if (is_string($request->header['control_line'] ?? null)) {
            $header['control_line'] = $request->header['control_line'];
            if ($ok && ($pending['is_status'] ?? false)) {
                $decoded = json_decode($request->header['control_line'], true);
                if (is_array($decoded)) {
                    $this->updateCachedPanelFromStatus($decoded);
                }
            }
        }
        if (is_string($request->header['stderr'] ?? null)) {
            $header['stderr'] = $request->header['stderr'];
        }
        $pending['deferred']->resolve(new Frame($header));

        return new Frame(['ok' => true, 'request_id' => $requestId]);
    }

    /**
     * Outbound IPC invoke: forwards a policy-checked logical action to a paired peer over encrypted TCP.
     *
     * @return PromiseInterface<Frame>
     */
    public function invokeIpc(Frame $request): PromiseInterface
    {
        $peerId = self::resolveTargetPeer($request->header);
        if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1) {
            return resolve(new Frame(['error' => 'invalid peer id']));
        }
        $peer = $this->node->trustStore->get($peerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return resolve(new Frame(['error' => 'peer is not trusted or has been revoked']));
        }
        $endpoints = $this->currentEndpoints();
        if (!isset($endpoints[$peerId])) {
            return resolve(new Frame(['error' => 'no endpoint configured for peer ' . $peerId]));
        }

        try {
            self::resolveInvokeScope($request);
        } catch (InvalidArgumentException $e) {
            return resolve(new Frame(['error' => $e->getMessage()]));
        }

        $timeoutMs = is_int($request->header['timeout_ms'] ?? null)
            ? max(1000, min(self::MAX_INVOKE_TIMEOUT_MS, $request->header['timeout_ms']))
            : 30_000;

        $wireHeader = [
            'op' => 'bsm.invoke',
            'script' => $request->header['script'],
            'args' => $request->header['args'],
            'timeout_ms' => $timeoutMs,
        ];
        if (is_string($request->header['region'] ?? null)) {
            $wireHeader['region'] = $request->header['region'];
        }
        if (($request->header['confirmed'] ?? false) === true) {
            $wireHeader['confirmed'] = true;
            if (is_string($request->header['receipt_id'] ?? null)) {
                $wireHeader['receipt_id'] = $request->header['receipt_id'];
            }
        }

        $client = new TcpTransportClient(
            'tcp://' . $endpoints[$peerId],
            $this->node->identity,
            $this->node->trustStore,
            $timeoutMs / 1000.0,
            $this->node->loop,
        );

        return $client->sendFrame(new Frame($wireHeader))->then(
            function (Frame $reply) use ($peerId): Frame {
                $this->lastSeen[$peerId] = time();

                return $reply;
            },
            static fn (Throwable $e): Frame => new Frame([
                'ok' => false,
                'timed_out' => str_contains(strtolower($e->getMessage()), 'timed out'),
                'error' => PrivacySanitizer::sanitizeString($e->getMessage()),
            ]),
        );
    }

    /**
     * Inbound R3 network handler for `bsm.invoke`. Enqueues for the owning launcher's bsm.next loop
     * using the peer's actual granted TrustStore scopes (never trusting caller-supplied scopes).
     *
     * @return PromiseInterface<Frame>
     */
    public function invokeNetwork(Frame $frame, string $remotePeerId): PromiseInterface
    {
        $peer = $this->node->trustStore->get($remotePeerId);
        if ($peer === null || $peer->revoked || $peer->isExpired()) {
            return resolve(new Frame(['error' => 'untrusted peer']));
        }
        $this->lastSeen[$remotePeerId] = time();

        if ($this->waiters === [] && count($this->queue) >= self::MAX_QUEUED_ACTIONS) {
            return resolve(new Frame([
                'ok' => false,
                'exit' => -1,
                'timed_out' => false,
                'error' => 'action queue is full',
            ]));
        }

        // Always generate request IDs server-side to prevent cross-peer collision or hijack.
        $requestId = 'req-' . bin2hex(random_bytes(8));

        $timeoutMs = is_int($frame->header['timeout_ms'] ?? null)
            ? max(1000, min(self::MAX_INVOKE_TIMEOUT_MS, $frame->header['timeout_ms']))
            : 30_000;

        $item = [
            'request_id' => $requestId,
            'peer_id' => $remotePeerId,
            'script' => (string) $frame->header['script'],
            'args' => array_values($frame->header['args']),
            'scopes' => array_values(array_map(static fn (CapabilityScope $s): string => $s->value, $peer->grantedScopes)),
            'confirmed' => ($frame->header['confirmed'] ?? false) === true,
            'timeout_ms' => $timeoutMs,
        ];
        if (is_string($frame->header['region'] ?? null)) {
            $item['region'] = $frame->header['region'];
        }
        if (is_string($frame->header['receipt_id'] ?? null)) {
            $item['receipt_id'] = $frame->header['receipt_id'];
        }

        /** @var Deferred<Frame> $deferred */
        $deferred = new Deferred();
        $timer = $this->node->loop->addTimer($timeoutMs / 1000.0, function () use ($requestId, $deferred): void {
            if (!isset($this->pendingInvokes[$requestId])) {
                return;
            }
            unset($this->pendingInvokes[$requestId]);
            $deferred->resolve(new Frame([
                'ok' => false,
                'exit' => -1,
                'timed_out' => true,
                'error' => 'local launcher did not answer before timeout',
            ]));
        });
        $isStatus = $item['script'] === 'shard_group' && (($item['args'][0] ?? null) === 'status');
        $this->pendingInvokes[$requestId] = [
            'deferred' => $deferred,
            'timer' => $timer,
            'peer_id' => $remotePeerId,
            'is_status' => $isStatus,
        ];

        if ($this->waiters !== []) {
            $waiter = array_shift($this->waiters);
            $this->node->loop->cancelTimer($waiter['timer']);
            $waiter['deferred']->resolve(new Frame(['ok' => true, 'request' => $item]));
        } else {
            $this->queue[] = $item;
        }

        return $deferred->promise();
    }

    public function handleTunnels(Frame $request): Frame
    {
        $action = $request->header['action'] ?? 'list';
        if ($action === 'list') {
            return new Frame(['ok' => true, 'tunnels' => $this->tunnelStatuses()]);
        }
        if ($action !== 'sync') {
            return new Frame(['error' => 'unsupported tunnels action']);
        }

        $rawSpecs = $request->header['tunnels'] ?? null;
        if (!is_array($rawSpecs)) {
            return new Frame(['error' => 'tunnels must be an array']);
        }

        $validated = [];
        $usedPorts = [];
        foreach ($rawSpecs as $spec) {
            if (!is_array($spec)) {
                return new Frame(['error' => 'each tunnel entry must be an object']);
            }
            $purpose = $spec['purpose'] ?? null;
            $region = $spec['region'] ?? '';
            $host = $spec['host'] ?? '';
            $peerId = $spec['peer_id'] ?? null;
            $localPort = $spec['local_port'] ?? null;
            $remotePort = $spec['remote_port'] ?? null;
            $bind = $spec['bind'] ?? '127.0.0.1';

            if (!is_string($purpose) || !in_array($purpose, self::ALLOWED_TUNNEL_PURPOSES, true)) {
                return new Frame(['error' => 'invalid tunnel purpose']);
            }
            if (!is_string($region) || !is_string($host)) {
                return new Frame(['error' => 'tunnel region and host must be strings']);
            }
            if (!is_string($peerId) || preg_match(self::PEER_ID_PATTERN, $peerId) !== 1) {
                return new Frame(['error' => 'invalid tunnel peer_id']);
            }
            if ($bind !== '127.0.0.1') {
                return new Frame(['error' => 'tunnel bind must be 127.0.0.1']);
            }
            if (!is_int($localPort) || $localPort < 1024 || $localPort > 65535 || !is_int($remotePort) || $remotePort < 1024 || $remotePort > 65535) {
                return new Frame(['error' => 'tunnel ports must be integers between 1024 and 65535']);
            }
            if (isset($usedPorts[$localPort])) {
                return new Frame(['error' => 'duplicate local tunnel port: ' . $localPort]);
            }
            $usedPorts[$localPort] = true;

            $key = "{$peerId}:{$localPort}:{$remotePort}";
            $validated[$key] = [
                'purpose' => $purpose,
                'region' => $region,
                'host' => $host,
                'peer_id' => $peerId,
                'local_port' => $localPort,
                'remote_port' => $remotePort,
            ];
        }

        // Close forwards that are no longer desired.
        foreach (array_keys($this->tunnelSpecs) as $key) {
            if (!isset($validated[$key])) {
                $fwdId = $this->tunnelSpecs[$key]['forward_id'];
                if ($fwdId !== null) {
                    $this->tunnels->closeForward($fwdId);
                }
                unset($this->tunnelSpecs[$key]);
            }
        }

        $endpoints = $this->currentEndpoints();
        foreach ($validated as $key => $spec) {
            if (isset($this->tunnelSpecs[$key]) && $this->tunnelSpecs[$key]['active']) {
                $this->tunnelSpecs[$key]['purpose'] = $spec['purpose'];
                $this->tunnelSpecs[$key]['region'] = $spec['region'];
                $this->tunnelSpecs[$key]['host'] = $spec['host'];
                continue;
            }

            $peer = $this->node->trustStore->get($spec['peer_id']);
            if ($peer === null || $peer->revoked || $peer->isExpired()) {
                $this->tunnelSpecs[$key] = [...$spec, 'forward_id' => null, 'active' => false, 'error' => 'peer is not trusted or has been revoked'];
                continue;
            }
            if (!isset($endpoints[$spec['peer_id']])) {
                $this->tunnelSpecs[$key] = [...$spec, 'forward_id' => null, 'active' => false, 'error' => 'no endpoint configured for peer'];
                continue;
            }

            try {
                $opened = $this->tunnels->openForward($endpoints[$spec['peer_id']], $spec['local_port'], $spec['remote_port'], '127.0.0.1');
                $this->tunnelSpecs[$key] = [...$spec, 'forward_id' => $opened['id'], 'active' => true, 'error' => null];
            } catch (Throwable $e) {
                $this->tunnelSpecs[$key] = [...$spec, 'forward_id' => null, 'active' => false, 'error' => PrivacySanitizer::sanitizeString($e->getMessage())];
            }
        }

        return new Frame(['ok' => true, 'tunnels' => $this->tunnelStatuses()]);
    }

    /**
     * Resolve the required rigmesh CapabilityScope for an incoming/outbound bsm.invoke frame.
     * Mirrors MeshActionPolicy.cs fail-closed rules.
     */
    public static function resolveInvokeScope(Frame $frame): CapabilityScope
    {
        $script = $frame->header['script'] ?? null;
        if (!is_string($script) || !in_array($script, self::ALLOWED_SCRIPTS, true)) {
            throw new InvalidArgumentException('unknown or forbidden script');
        }
        $args = $frame->header['args'] ?? null;
        if (!is_array($args) || $args === [] || count($args) > self::MAX_ARGS) {
            throw new InvalidArgumentException('args must be a non-empty array of up to ' . self::MAX_ARGS . ' strings');
        }
        foreach ($args as $arg) {
            if (!is_string($arg) || preg_match('/[\x00\r\n]/', $arg) === 1) {
                throw new InvalidArgumentException('invalid argument');
            }
            foreach (self::FORBIDDEN_FLAGS as $flag) {
                if (strcasecmp($arg, $flag) === 0 || strncasecmp($arg, $flag . '=', strlen($flag) + 1) === 0) {
                    throw new InvalidArgumentException('forbidden flag: ' . $flag);
                }
            }
        }
        $verb = $args[0];

        return match ($script) {
            'shard_group' => match ($verb) {
                'status', 'diagnose', 'check-update' => CapabilityScope::Observe,
                'start', 'thaw', 'stop', 'restart', 'freeze' => CapabilityScope::Lifecycle,
                'stage', 'clear-travel-hold', 'heal' => CapabilityScope::Control,
                default => throw new InvalidArgumentException('verb is not allowed remotely: ' . $verb),
            },
            'gaia_host' => match ($verb) {
                'status', 'diagnose', 'check-update' => CapabilityScope::Observe,
                default => throw new InvalidArgumentException('gaia_host verb is not allowed remotely: ' . $verb),
            },
            'transfer_agent' => match ($verb) {
                'stuck' => CapabilityScope::Observe,
                'abort-stale' => CapabilityScope::Control,
                default => throw new InvalidArgumentException('transfer_agent verb is not allowed remotely: ' . $verb),
            },
        };
    }

    public function shutdown(): void
    {
        $this->closeTunnelsAndQueues('node shutting down', estop: false);
    }

    private function closeTunnelsAndQueues(string $reason, bool $estop): void
    {
        $this->tunnels->closeAll();
        $this->tunnelSpecs = [];
        $this->queue = [];
        $this->queuedBuildJobs = [];
        $this->queuedActions = [];
        if ($estop) {
            foreach (array_keys($this->pendingOffers) as $norm) {
                $this->consumedTokens[$norm] = true;
            }
            $this->pendingOffers = [];
        }

        $waiters = $this->waiters;
        $this->waiters = [];
        foreach ($waiters as $entry) {
            $this->node->loop->cancelTimer($entry['timer']);
            $header = ['ok' => true, 'request' => null];
            if ($estop) {
                $header['estop'] = true;
            }
            $entry['deferred']->resolve(new Frame($header));
        }

        $pending = $this->pendingInvokes;
        $this->pendingInvokes = [];
        foreach ($pending as $entry) {
            $this->node->loop->cancelTimer($entry['timer']);
            $entry['deferred']->resolve(new Frame([
                'ok' => false,
                'exit' => -1,
                'timed_out' => false,
                'error' => $reason,
            ]));
        }
    }

    /**
     * Resolve target peer for IPC forwarding, accepting canonical `peer` with `peer_id` fallback.
     *
     * @param array<string, mixed> $header
     */
    private static function resolveTargetPeer(array $header): mixed
    {
        $peer = $header['peer'] ?? null;
        if ($peer !== null && $peer !== '') {
            return $peer;
        }

        return $header['peer_id'] ?? null;
    }

    /**
     * @return list<CapabilityScope>
     */
    private static function parseScopes(mixed $raw): array
    {
        if (!is_array($raw) || $raw === []) {
            throw new InvalidArgumentException('at least one scope is required');
        }
        $scopes = [];
        $seen = [];
        foreach ($raw as $value) {
            if (!is_string($value) || !in_array($value, self::ALLOWED_SCOPES, true)) {
                throw new InvalidArgumentException('unsupported mesh scope');
            }
            if (!isset($seen[$value])) {
                $seen[$value] = true;
                $scopes[] = CapabilityScope::from($value);
            }
        }

        return $scopes;
    }

    /**
     * @return array<string, string>
     */
    private function currentEndpoints(): array
    {
        if ($this->state !== null) {
            $this->endpoints = $this->state->loadPeerEndpoints();
        }

        return $this->endpoints;
    }

    /**
     * @return list<array<string, mixed>>
     */
    private function tunnelStatuses(): array
    {
        $rows = [];
        foreach ($this->tunnelSpecs as $spec) {
            $row = [
                'purpose' => $spec['purpose'],
                'region' => $spec['region'],
                'host' => $spec['host'],
                'peer_id' => $spec['peer_id'],
                'local_port' => $spec['local_port'],
                'remote_port' => $spec['remote_port'],
                'active' => $spec['active'],
            ];
            if ($spec['error'] !== null) {
                $row['error'] = $spec['error'];
            }
            $rows[] = $row;
        }

        return $rows;
    }
}
