<?php

declare(strict_types=1);

namespace Valzargaming\BsmMesh;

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

    private const array ALLOWED_SCOPES = ['observe', 'lifecycle', 'control'];
    private const array ALLOWED_TUNNEL_PURPOSES = ['game', 'transfer', 'doorman', 'relay_control'];
    private const array ALLOWED_PROVENANCES = ['measured', 'simulated', 'untested'];
    private const array ALLOWED_SCRIPTS = ['shard_group', 'gaia_host', 'transfer_agent'];
    private const array FORBIDDEN_FLAGS = [
        '--config', '--store', '--peer-store', '--peer-url', '--peer-token-file',
        '--root', '--force', '--skip-countdown', '--unsaved',
    ];
    private const string PEER_ID_PATTERN = '/^[A-Za-z0-9._-]{1,64}$/D';
    private const string REQUEST_ID_PATTERN = '/^[A-Za-z0-9._-]{1,128}$/D';
    private const int MAX_ARGS = 16;

    private readonly ?PersistentNodeState $state;
    private readonly TunnelClient $tunnels;
    private readonly ?string $hostId;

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
    /** @var list<array{deferred: Deferred<Frame>, timer: TimerInterface}> */
    private array $waiters = [];
    /** @var array<string, array{deferred: Deferred<Frame>, timer: TimerInterface}> */
    private array $pendingInvokes = [];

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

    public function __construct(
        private readonly Node $node,
        ?PersistentNodeState $state = null,
        ?TunnelClient $tunnels = null,
        ?string $hostId = null,
    ) {
        $this->state = $state;
        $this->tunnels = $tunnels ?? new TunnelClient($node->identity, $node->trustStore, $node->loop);
        $rawHostId = $hostId ?? getenv('CIV13_HOST_ID');
        $trimmedHostId = is_string($rawHostId) ? trim($rawHostId) : '';
        $this->hostId = $trimmedHostId !== '' && preg_match(self::PEER_ID_PATTERN, $trimmedHostId) === 1
            ? $trimmedHostId
            : null;
        if ($this->state !== null) {
            $this->endpoints = $this->state->loadPeerEndpoints();
        }
    }

    public static function register(
        Node $node,
        ?PersistentNodeState $state = null,
        ?TunnelClient $tunnels = null,
        ?string $hostId = null,
    ): self {
        $app = new self($node, $state, $tunnels, $hostId);
        $node->registerIpcOp('bsm.hello', $app->hello(...));
        $node->registerIpcOp('bsm.peers', $app->peers(...));
        $node->registerIpcOp('bsm.metrics', $app->metricsIpc(...));
        $node->registerIpcOp('bsm.pair.begin', $app->pairBegin(...));
        $node->registerIpcOp('bsm.pair.accept', $app->pairAccept(...));
        $node->registerIpcOp('bsm.revoke', $app->revoke(...));
        $node->registerIpcOp('bsm.estop', $app->estop(...));
        $node->registerIpcOp('bsm.next', $app->next(...));
        $node->registerIpcOp('bsm.reply', $app->reply(...));
        $node->registerIpcOp('bsm.invoke', $app->invokeIpc(...));
        $node->registerIpcOp('bsm.tunnels', $app->handleTunnels(...));

        $node->registerNetworkOp('bsm.metrics', CapabilityScope::Observe, $app->metricsNetwork(...));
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
        $peerId = $request->header['peer'] ?? null;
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
     * @return PromiseInterface<Frame>
     */
    public function next(Frame $request): PromiseInterface
    {
        if ($this->queue !== []) {
            $item = array_shift($this->queue);

            return resolve(new Frame(['ok' => true, 'request' => $item]));
        }

        $timeoutMs = $request->header['timeout_ms'] ?? 25_000;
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
        if (!isset($this->pendingInvokes[$requestId])) {
            return new Frame(['error' => 'unknown or expired request_id']);
        }

        $pending = $this->pendingInvokes[$requestId];
        unset($this->pendingInvokes[$requestId]);
        $this->node->loop->cancelTimer($pending['timer']);

        $header = [
            'ok' => (bool) ($request->header['ok'] ?? false),
            'exit' => is_int($request->header['exit'] ?? null) ? $request->header['exit'] : -1,
            'timed_out' => (bool) ($request->header['timed_out'] ?? false),
        ];
        if (is_string($request->header['control_line'] ?? null)) {
            $header['control_line'] = $request->header['control_line'];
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
        $peerId = $request->header['peer'] ?? null;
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
            ? max(1000, min(300_000, $request->header['timeout_ms']))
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

        $requestId = is_string($frame->header['request_id'] ?? null) && preg_match(self::REQUEST_ID_PATTERN, $frame->header['request_id']) === 1
            ? $frame->header['request_id']
            : 'req-' . bin2hex(random_bytes(8));

        $timeoutMs = is_int($frame->header['timeout_ms'] ?? null)
            ? max(1000, min(300_000, $frame->header['timeout_ms']))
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
        $this->pendingInvokes[$requestId] = ['deferred' => $deferred, 'timer' => $timer];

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
            $disk = $this->state->loadPeerEndpoints();
            foreach ($disk as $peerId => $addr) {
                $this->endpoints[$peerId] = $addr;
            }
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
