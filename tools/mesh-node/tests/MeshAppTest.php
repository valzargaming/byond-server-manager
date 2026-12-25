<?php

declare(strict_types=1);

namespace Valzargaming\BsmMesh\Tests;

use PHPUnit\Framework\TestCase;
use React\EventLoop\Loop;
use React\Promise\PromiseInterface;
use React\Socket\ConnectionInterface;
use React\Socket\Connector;
use React\Socket\SocketServer;
use Valgorithms\Rigmesh\Env\EnvDoctor;
use Valgorithms\Rigmesh\Hardware\Backend\PhpCpuBackend;
use Valgorithms\Rigmesh\Hardware\HardwareRegistry;
use Valgorithms\Rigmesh\Node;
use Valgorithms\Rigmesh\PersistentNodeState;
use Valgorithms\Rigmesh\Protocol\Dto\NodeCapabilityProfile;
use Valgorithms\Rigmesh\Protocol\Enum\CapabilityScope;
use Valgorithms\Rigmesh\Protocol\Framing\Frame;
use Valgorithms\Rigmesh\Protocol\Framing\FrameCodec;
use Valgorithms\Rigmesh\Security\DeviceIdentity;
use Valgorithms\Rigmesh\Security\SharePolicy;
use Valgorithms\Rigmesh\Security\TrustStore;
use Valgorithms\Rigmesh\Service\IpcService;
use Valgorithms\Rigmesh\Transport\LinkInfo;
use Valgorithms\Rigmesh\Transport\TcpTransportClient;
use Valgorithms\Rigmesh\Transport\TransportInterface;
use Valzargaming\BsmMesh\MeshApp;

use function React\Promise\resolve;

final class MeshAppTest extends TestCase
{
    /** @var list<string> */
    private array $dirs = [];

    protected function tearDown(): void
    {
        foreach ($this->dirs as $dir) {
            $this->removeTree($dir);
        }
        $this->dirs = [];
    }

    private function removeTree(string $path): void
    {
        if (is_link($path) || is_file($path)) {
            @unlink($path);

            return;
        }
        if (!is_dir($path)) {
            return;
        }
        $entries = @scandir($path);
        if (is_array($entries)) {
            foreach ($entries as $entry) {
                if ($entry === '.' || $entry === '..') {
                    continue;
                }
                $this->removeTree($path . DIRECTORY_SEPARATOR . $entry);
            }
        }
        @rmdir($path);
    }

    public function testHelloOverLoopbackIpc(): void
    {
        $state = $this->tempDir();
        $loop = Loop::get();
        $node = Node::localOnly(new EnvDoctor([]), $loop);
        MeshApp::register($node, new PersistentNodeState($state));
        $info = (new IpcService($node, $state))->start();

        self::assertSame('127.0.0.1', $info['host']);
        $token = trim((string) file_get_contents($state . DIRECTORY_SEPARATOR . 'ipc-token'));

        $reply = $this->request((int) $info['port'], ['op' => 'bsm.hello', 'token' => $token]);
        self::assertTrue($reply->header['ok'] ?? false);
        self::assertSame(MeshApp::SCHEMA, $reply->header['schema']);
        self::assertSame(MeshApp::VERSION, $reply->header['version']);
        self::assertSame(PHP_VERSION, $reply->header['php_version']);
        self::assertFalse($reply->header['network_exposed']);
        self::assertNotSame('', $reply->header['peer_id']);

        $denied = $this->request((int) $info['port'], ['op' => 'bsm.hello', 'token' => str_repeat('0', 64)]);
        self::assertSame('unauthorized', $denied->header['error'] ?? null);

        $node->stop();
        self::assertFileDoesNotExist($state . DIRECTORY_SEPARATOR . 'ipc.json');
    }

    public function testPairingPeersRevokeAndEstop(): void
    {
        $state = $this->tempDir();
        $loop = Loop::get();
        $node = Node::localOnly(new EnvDoctor([]), $loop);
        MeshApp::register($node, new PersistentNodeState($state));
        $info = (new IpcService($node, $state))->start();
        $token = trim((string) file_get_contents($state . DIRECTORY_SEPARATOR . 'ipc-token'));
        $port = (int) $info['port'];

        $offer = $this->request($port, ['op' => 'bsm.pair.begin', 'token' => $token, 'scopes' => ['observe', 'lifecycle'], 'ttl_seconds' => 120]);
        self::assertTrue($offer->header['ok'] ?? false);
        $pairCode = (string) $offer->header['pairing_token'];

        $peerId = DeviceIdentity::generate();
        $accepted = $this->request($port, [
            'op' => 'bsm.pair.accept',
            'token' => $token,
            'pairing_token' => $pairCode,
            'scopes' => ['observe', 'control'],
            'public_key_b64' => base64_encode($peerId->publicKey),
            'label' => 'box2',
            'address' => '127.0.0.1:45121',
        ]);
        self::assertTrue($accepted->header['ok'] ?? false);
        self::assertSame($peerId->peerId, $accepted->header['peer_id']);
        self::assertSame(['observe'], $accepted->header['scopes'], 'accepted scopes intersect offer scopes');

        $replay = $this->request($port, [
            'op' => 'bsm.pair.accept',
            'token' => $token,
            'pairing_token' => $pairCode,
            'scopes' => ['observe'],
            'public_key_b64' => base64_encode($peerId->publicKey),
        ]);
        self::assertArrayHasKey('error', $replay->header);

        $peers = $this->request($port, ['op' => 'bsm.peers', 'token' => $token]);
        self::assertCount(1, $peers->header['peers']);
        self::assertSame('box2', $peers->header['peers'][0]['label']);

        $revoked = $this->request($port, ['op' => 'bsm.revoke', 'token' => $token, 'peer_id' => $peerId->peerId]);
        self::assertTrue($revoked->header['revoked'] ?? false);
        self::assertSame([], $this->request($port, ['op' => 'bsm.peers', 'token' => $token])->header['peers']);

        $estop = $this->request($port, ['op' => 'bsm.estop', 'token' => $token, 'reason' => 'operator test']);
        self::assertTrue($estop->header['emergency_stopped'] ?? false);
        self::assertSame('operator test', $estop->header['reason']);

        $node->stop();
    }

    public function testTwoNodeEncryptedInvokeScopeRefusalAndTunnels(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);

        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control]);

        // Node B grants Node A Observe + Lifecycle (no Control) first to verify scope refusal.
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );

        $echo = new SocketServer('127.0.0.1:0', [], $loop);
        $echoPort = (int) parse_url((string) $echo->getAddress(), PHP_URL_PORT);
        $echo->on('connection', static function (ConnectionInterface $conn): void {
            $conn->on('data', static function (string $data) use ($conn): void {
                $conn->write($data);
            });
        });

        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);

        $appA = MeshApp::register($nodeA, $pStateA);
        $appB = MeshApp::register($nodeB, $pStateB);

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $tunB = $nodeB->startTunnelServer([$echoPort], '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));

        $infoA = (new IpcService($nodeA, $stateA))->start();
        $infoB = (new IpcService($nodeB, $stateB))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));
        $tokB = trim((string) file_get_contents($stateB . DIRECTORY_SEPARATOR . 'ipc-token'));

        // Observe-scoped invoke works end-to-end: A(bsm.invoke) -> encrypted TCP -> B(bsm.next) -> B(bsm.reply) -> A.
        $invokeFrame = new Frame([
            'op' => 'bsm.invoke',
            'peer' => $idB->peerId,
            'script' => 'shard_group',
            'region' => 'ocean',
            'args' => ['status', '--region', 'ocean'],
            'timeout_ms' => 5000,
        ]);
        $invokeResult = null;
        $workerSeen = null;
        $timer = $loop->addTimer(5.0, static fn () => $loop->stop());

        $appA->invokeIpc($invokeFrame)->then(static function (Frame $r) use (&$invokeResult, $loop): void {
            $invokeResult = $r;
            $loop->stop();
        });
        $appB->next(new Frame(['op' => 'bsm.next', 'timeout_ms' => 3000]))->then(static function (Frame $r) use (&$workerSeen, $appB): void {
            $workerSeen = $r->header['request'] ?? null;
            if (is_array($workerSeen)) {
                $appB->reply(new Frame([
                    'op' => 'bsm.reply',
                    'request_id' => $workerSeen['request_id'],
                    'ok' => true,
                    'exit' => 0,
                    'timed_out' => false,
                    'control_line' => '{"ok":true,"region":"ocean"}',
                    'stderr' => '',
                ]));
            }
        });
        $loop->run();
        $loop->cancelTimer($timer);

        self::assertIsArray($workerSeen);
        self::assertSame('ocean', $workerSeen['region']);
        self::assertTrue($invokeResult?->header['ok'] ?? false);
        self::assertSame('{"ok":true,"region":"ocean"}', $invokeResult?->header['control_line'] ?? null);

        // Control-scoped invoke must be refused when Node A only holds Observe + Lifecycle on Node B.
        $deniedResult = null;
        $timer = $loop->addTimer(3.0, static fn () => $loop->stop());
        $appA->invokeIpc(new Frame([
            'op' => 'bsm.invoke',
            'peer' => $idB->peerId,
            'script' => 'shard_group',
            'region' => 'ocean',
            'args' => ['heal', '--region', 'ocean', '--finding', 'L1'],
            'timeout_ms' => 3000,
        ]))->then(static function (Frame $r) use (&$deniedResult, $loop): void {
            $deniedResult = $r;
            $loop->stop();
        });
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertArrayHasKey('error', $deniedResult?->header ?? []);

        // Grant Control on Node B and open an encrypted loopback tunnel through bsm.tunnels sync.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control]);
        $pStateA->savePeerEndpoint($idB->peerId, substr($tunB, 6));

        $probe = stream_socket_server('tcp://127.0.0.1:0');
        self::assertIsResource($probe);
        $localPort = (int) parse_url('tcp://' . stream_socket_get_name($probe, false), PHP_URL_PORT);
        fclose($probe);

        $synced = $this->request((int) $infoA['port'], [
            'op' => 'bsm.tunnels',
            'token' => $tokA,
            'action' => 'sync',
            'tunnels' => [[
                'purpose' => 'game',
                'region' => 'ocean',
                'host' => 'box2',
                'peer_id' => $idB->peerId,
                'local_port' => $localPort,
                'remote_port' => $echoPort,
                'bind' => '127.0.0.1',
            ]],
        ]);
        self::assertTrue($synced->header['ok'] ?? false);
        self::assertTrue($synced->header['tunnels'][0]['active'] ?? false);

        $echoed = '';
        $timer = $loop->addTimer(4.0, static fn () => $loop->stop());
        (new Connector(['dns' => false, 'timeout' => 3.0], $loop))->connect("127.0.0.1:{$localPort}")->then(
            static function (ConnectionInterface $conn) use (&$echoed, $loop): void {
                $conn->on('data', static function (string $chunk) use (&$echoed, $conn, $loop): void {
                    $echoed .= $chunk;
                    if ($echoed === 'bsm-echo-ok') {
                        $conn->close();
                        $loop->stop();
                    }
                });
                $conn->write('bsm-echo-ok');
            },
            static fn () => $loop->stop(),
        );
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertSame('bsm-echo-ok', $echoed);

        // Estop tears down tunnels immediately.
        $this->request((int) $infoA['port'], ['op' => 'bsm.estop', 'token' => $tokA]);
        self::assertSame([], $this->request((int) $infoA['port'], ['op' => 'bsm.tunnels', 'token' => $tokA])->header['tunnels']);
        self::assertNotSame('', $tokB);
        self::assertNotSame(0, (int) $infoB['port']);

        $nodeA->stop();
        $nodeB->stop();
        $echo->close();
    }

    public function testMetricsOverLoopbackIpcAndFeatures(): void
    {
        if (class_exists(\Valgorithms\Rigmesh\System\HostMetrics::class) && method_exists(\Valgorithms\Rigmesh\System\HostMetrics::class, 'resetCpuBaseline')) {
            \Valgorithms\Rigmesh\System\HostMetrics::resetCpuBaseline();
        }
        $state = $this->tempDir();
        $pState = new PersistentNodeState($state);
        $pState->saveVerifiedFeatures(['avx2', 'nvenc']);
        $loop = Loop::get();
        $node = Node::localOnly(new EnvDoctor([]), $loop);
        MeshApp::register($node, $pState, hostId: 'box1');
        $info = (new IpcService($node, $state))->start();
        $token = trim((string) file_get_contents($state . DIRECTORY_SEPARATOR . 'ipc-token'));
        $port = (int) $info['port'];

        $reply = $this->request($port, ['op' => 'bsm.metrics', 'token' => $token]);
        self::assertTrue($reply->header['ok'] ?? false);
        self::assertSame('box1', $reply->header['host_id']);
        self::assertSame($node->identity->peerId, $reply->header['peer_id']);
        self::assertTrue($reply->header['online'] ?? false);
        self::assertArrayHasKey('free_cores', $reply->header);
        self::assertArrayHasKey('cpu_utilization_pct', $reply->header);
        self::assertArrayHasKey('thermal_celsius', $reply->header);
        self::assertArrayHasKey('battery_pct', $reply->header);
        self::assertNull($reply->header['free_cores'], 'free_cores stays null when rigmesh does not measure idle CPU cores');
        self::assertArrayHasKey('logical_cores', $reply->header);
        self::assertArrayHasKey('free_memory_mb', $reply->header);
        self::assertArrayHasKey('total_memory_mb', $reply->header);
        self::assertArrayHasKey('free_disk_mb', $reply->header);
        self::assertSame([], $reply->header['used_ports']);
        self::assertSame(['avx2', 'nvenc'], $reply->header['features']);
        self::assertContains($reply->header['provenance'], ['measured', 'simulated', 'untested']);

        // Second sample after a short delay verifies live CPU utilization/free_cores invariants when measured.
        usleep(40_000);
        $second = $this->request($port, ['op' => 'bsm.metrics', 'token' => $token]);
        self::assertTrue($second->header['ok'] ?? false);
        if ($second->header['cpu_utilization_pct'] === null) {
            self::assertNull($second->header['free_cores']);
        } else {
            self::assertIsNumeric($second->header['cpu_utilization_pct']);
            self::assertGreaterThanOrEqual(0.0, (float) $second->header['cpu_utilization_pct']);
            self::assertLessThanOrEqual(100.0, (float) $second->header['cpu_utilization_pct']);
            if (is_int($second->header['logical_cores'] ?? null)) {
                self::assertIsNumeric($second->header['free_cores']);
                self::assertGreaterThanOrEqual(0.0, (float) $second->header['free_cores']);
                self::assertLessThanOrEqual((float) $second->header['logical_cores'], (float) $second->header['free_cores']);
            }
        }
        if ($second->header['thermal_celsius'] !== null) {
            self::assertGreaterThanOrEqual(-50.0, (float) $second->header['thermal_celsius']);
            self::assertLessThanOrEqual(200.0, (float) $second->header['thermal_celsius']);
        }
        if ($second->header['battery_pct'] !== null) {
            self::assertIsInt($second->header['battery_pct']);
            self::assertGreaterThanOrEqual(0, $second->header['battery_pct']);
            self::assertLessThanOrEqual(100, $second->header['battery_pct']);
        }

        $denied = $this->request($port, ['op' => 'bsm.metrics', 'token' => str_repeat('0', 64)]);
        self::assertSame('unauthorized', $denied->header['error'] ?? null);

        $invalidPeer = $this->request($port, ['op' => 'bsm.metrics', 'token' => $token, 'peer' => '../bad']);
        self::assertArrayHasKey('error', $invalidPeer->header);

        $node->stop();
    }

    public function testTwoNodeEncryptedMetricsScopeRevocationAndRelayControlTunnel(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $pStateB->saveVerifiedFeatures(['sse42']);

        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe]);

        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );

        $echo = new SocketServer('127.0.0.1:0', [], $loop);
        $echoPort = (int) parse_url((string) $echo->getAddress(), PHP_URL_PORT);
        $echo->on('connection', static function (ConnectionInterface $conn): void {
            $conn->on('data', static function (string $data) use ($conn): void {
                $conn->write($data);
            });
        });

        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);

        $appA = MeshApp::register($nodeA, $pStateA, hostId: 'box1');
        MeshApp::register($nodeB, $pStateB, hostId: 'box2');

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $tunB = $nodeB->startTunnelServer([$echoPort], '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));

        $infoA = (new IpcService($nodeA, $stateA))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));

        // Remote bsm.metrics works when Node A holds Observe scope on Node B.
        $remoteMetrics = $this->request((int) $infoA['port'], [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer' => $idB->peerId,
        ]);
        self::assertTrue($remoteMetrics->header['ok'] ?? false);
        self::assertSame('box2', $remoteMetrics->header['host_id']);
        self::assertSame($idB->peerId, $remoteMetrics->header['peer_id']);
        self::assertTrue($remoteMetrics->header['online'] ?? false);
        self::assertArrayHasKey('cpu_utilization_pct', $remoteMetrics->header);
        self::assertArrayHasKey('thermal_celsius', $remoteMetrics->header);
        self::assertArrayHasKey('battery_pct', $remoteMetrics->header);
        if ($remoteMetrics->header['cpu_utilization_pct'] === null) {
            self::assertNull($remoteMetrics->header['free_cores']);
        } elseif (is_int($remoteMetrics->header['logical_cores'] ?? null)) {
            self::assertIsNumeric($remoteMetrics->header['free_cores']);
            self::assertLessThanOrEqual((float) $remoteMetrics->header['logical_cores'], (float) $remoteMetrics->header['free_cores']);
        }
        self::assertSame(['sse42'], $remoteMetrics->header['features']);
        self::assertContains($remoteMetrics->header['provenance'], ['measured', 'simulated', 'untested']);

        // Without Observe scope (only Lifecycle), R3 bsm.metrics is refused.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Lifecycle]);
        $noObserve = $this->request((int) $infoA['port'], [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer' => $idB->peerId,
        ]);
        self::assertArrayHasKey('error', $noObserve->header);

        // Once revoked on Node B, R3 bsm.metrics is refused.
        $trustB->revoke($idA->peerId);
        $revoked = $this->request((int) $infoA['port'], [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer' => $idB->peerId,
        ]);
        self::assertArrayHasKey('error', $revoked->header);

        // Restore trust on Node B and verify relay_control tunnel sync, used_ports reporting, and teardown.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control]);
        $pStateA->savePeerEndpoint($idB->peerId, substr($tunB, 6));

        $probe = stream_socket_server('tcp://127.0.0.1:0');
        self::assertIsResource($probe);
        $localPort = (int) parse_url('tcp://' . stream_socket_get_name($probe, false), PHP_URL_PORT);
        fclose($probe);

        $badPurpose = $this->request((int) $infoA['port'], [
            'op' => 'bsm.tunnels',
            'token' => $tokA,
            'action' => 'sync',
            'tunnels' => [[
                'purpose' => 'ssh',
                'region' => 'relay',
                'host' => 'box2',
                'peer_id' => $idB->peerId,
                'local_port' => $localPort,
                'remote_port' => $echoPort,
                'bind' => '127.0.0.1',
            ]],
        ]);
        self::assertArrayHasKey('error', $badPurpose->header);

        $synced = $this->request((int) $infoA['port'], [
            'op' => 'bsm.tunnels',
            'token' => $tokA,
            'action' => 'sync',
            'tunnels' => [[
                'purpose' => 'relay_control',
                'region' => 'relay',
                'host' => 'box2',
                'peer_id' => $idB->peerId,
                'local_port' => $localPort,
                'remote_port' => $echoPort,
                'bind' => '127.0.0.1',
            ]],
        ]);
        self::assertTrue($synced->header['ok'] ?? false);
        self::assertSame('relay_control', $synced->header['tunnels'][0]['purpose']);
        self::assertTrue($synced->header['tunnels'][0]['active'] ?? false);

        $localMetricsWithTunnel = $this->request((int) $infoA['port'], ['op' => 'bsm.metrics', 'token' => $tokA]);
        self::assertContains($localPort, $localMetricsWithTunnel->header['used_ports']);

        $echoed = '';
        $timer = $loop->addTimer(4.0, static fn () => $loop->stop());
        (new Connector(['dns' => false, 'timeout' => 3.0], $loop))->connect("127.0.0.1:{$localPort}")->then(
            static function (ConnectionInterface $conn) use (&$echoed, $loop): void {
                $conn->on('data', static function (string $chunk) use (&$echoed, $conn, $loop): void {
                    $echoed .= $chunk;
                    if ($echoed === 'relay-ctrl-ok') {
                        $conn->close();
                        $loop->stop();
                    }
                });
                $conn->write('relay-ctrl-ok');
            },
            static fn () => $loop->stop(),
        );
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertSame('relay-ctrl-ok', $echoed);

        // Tear down via sync with empty list and verify used_ports clears.
        $cleared = $this->request((int) $infoA['port'], [
            'op' => 'bsm.tunnels',
            'token' => $tokA,
            'action' => 'sync',
            'tunnels' => [],
        ]);
        self::assertTrue($cleared->header['ok'] ?? false);
        self::assertSame([], $cleared->header['tunnels']);
        $localMetricsAfter = $this->request((int) $infoA['port'], ['op' => 'bsm.metrics', 'token' => $tokA]);
        self::assertNotContains($localPort, $localMetricsAfter->header['used_ports']);

        // Calling revoke locally also removes peer trust and blocks outbound bsm.metrics.
        $appA->revoke(new Frame(['op' => 'bsm.revoke', 'peer_id' => $idB->peerId]));
        $afterLocalRevoke = $this->request((int) $infoA['port'], [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer' => $idB->peerId,
        ]);
        self::assertArrayHasKey('error', $afterLocalRevoke->header);

        $nodeA->stop();
        $nodeB->stop();
        $echo->close();
    }

    public function testPanelSnapshotOverIpcProviderAndNetwork(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe]);
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe]);

        $localNode = Node::localOnly(new EnvDoctor([]), $loop);
        $localState = $this->tempDir();
        MeshApp::register($localNode, new PersistentNodeState($localState), hostId: 'box1');
        $localInfo = (new IpcService($localNode, $localState))->start();
        $localTok = trim((string) file_get_contents($localState . DIRECTORY_SEPARATOR . 'ipc-token'));
        $localPort = (int) $localInfo['port'];

        // Push cached regions over IPC and verify non-allowlisted secret/path fields are stripped.
        $snap = $this->request($localPort, [
            'op' => 'bsm.panel.snapshot',
            'token' => $localTok,
            'regions' => [[
                'id' => 'ocean',
                'name' => 'Ocean Shard',
                'run' => 'AWAKE',
                'players' => 3,
                'mainland' => false,
                'host' => 'box1',
                'build' => 'up_to_date',
                'problems' => [['text' => 'lag']],
                'path' => '/secret/path',
                'token' => 'secret-token-value',
                'config' => ['db' => 'pw'],
            ]],
        ]);
        self::assertTrue($snap->header['ok'] ?? false);
        self::assertSame(MeshApp::PANEL_SCHEMA, $snap->header['schema']);
        self::assertSame('box1', $snap->header['host_id']);
        self::assertSame($localNode->identity->peerId, $snap->header['peer_id']);
        self::assertFalse($snap->header['wan_ready']);
        self::assertSame(0, $snap->header['tunnels_active']);
        self::assertIsArray($snap->header['host_metrics']);
        self::assertCount(1, $snap->header['regions']);
        $region = $snap->header['regions'][0];
        self::assertSame('ocean', $region['id']);
        self::assertSame('awake', $region['run']);
        self::assertSame('awake', $region['state']);
        self::assertSame(3, $region['players']);
        self::assertSame(1, $region['problems_count']);
        self::assertArrayNotHasKey('path', $region);
        self::assertArrayNotHasKey('token', $region);
        self::assertArrayNotHasKey('config', $region);
        $localNode->stop();

        // Provider + two-node R3 observe scope enforcement + invoke status cache refresh.
        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );
        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);
        MeshApp::register($nodeA, $pStateA, hostId: 'box1');
        $appB = MeshApp::register(
            $nodeB,
            $pStateB,
            hostId: 'box2',
            panelSnapshotProvider: static fn (): array => [
                'regions' => [[
                    'id' => 'mainland',
                    'name' => 'Mainland',
                    'run' => 'awake',
                    'players' => 5,
                    'mainland' => true,
                    'token' => 'must-not-leak',
                ]],
                'provenance' => 'simulated',
            ],
        );

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));
        $infoA = (new IpcService($nodeA, $stateA))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));

        $remoteSnap = $this->request((int) $infoA['port'], [
            'op' => 'bsm.panel.snapshot',
            'token' => $tokA,
            'peer' => $idB->peerId,
        ]);
        self::assertTrue($remoteSnap->header['ok'] ?? false);
        self::assertSame(MeshApp::PANEL_SCHEMA, $remoteSnap->header['schema']);
        self::assertTrue($remoteSnap->header['wan_ready']);
        self::assertSame('simulated', $remoteSnap->header['provenance']);
        self::assertSame('mainland', $remoteSnap->header['regions'][0]['id']);
        self::assertArrayNotHasKey('token', $remoteSnap->header['regions'][0]);

        // Network caller attempting to inject regions must not overwrite nodeB state.
        $networkRead = $appB->panelSnapshotNetwork(new Frame([
            'op' => 'bsm.panel.snapshot',
            'regions' => [['id' => 'spoofed', 'run' => 'stopped']],
        ]), $idA->peerId);
        self::assertSame('mainland', $networkRead->header['regions'][0]['id']);

        // Without observe scope, R3 bsm.panel.snapshot is refused.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Lifecycle]);
        $denied = $this->request((int) $infoA['port'], [
            'op' => 'bsm.panel.snapshot',
            'token' => $tokA,
            'peer' => $idB->peerId,
        ]);
        self::assertArrayHasKey('error', $denied->header);

        // bsm.invoke status reply refreshes cached regions on a node without provider.
        $nodeC = Node::localOnly(new EnvDoctor([]), $loop);
        $appC = MeshApp::register($nodeC, new PersistentNodeState($this->tempDir()), hostId: 'box3');
        $trustC = $nodeC->trustStore;
        $trustC->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe]);
        $timer = $loop->addTimer(3.0, static fn () => $loop->stop());
        $appC->invokeNetwork(new Frame([
            'op' => 'bsm.invoke',
            'script' => 'shard_group',
            'region' => 'desert',
            'args' => ['status', '--region', 'desert'],
            'timeout_ms' => 2000,
        ]), $idA->peerId)->then(static fn () => $loop->stop());
        $appC->next(new Frame(['op' => 'bsm.next', 'timeout_ms' => 1000]))->then(static function (Frame $r) use ($appC): void {
            $req = $r->header['request'] ?? null;
            if (is_array($req)) {
                $appC->reply(new Frame([
                    'op' => 'bsm.reply',
                    'request_id' => $req['request_id'],
                    'ok' => true,
                    'exit' => 0,
                    'control_line' => '{"id":"desert","state":"asleep","players":0,"secret":"drop-me"}',
                ]));
            }
        });
        $loop->run();
        $loop->cancelTimer($timer);
        $afterInvoke = $appC->panelSnapshotNetwork(new Frame(['op' => 'bsm.panel.snapshot']), $idA->peerId);
        self::assertSame('desert', $afterInvoke->header['regions'][0]['id']);
        self::assertSame('asleep', $afterInvoke->header['regions'][0]['run']);
        self::assertSame('asleep', $afterInvoke->header['regions'][0]['state']);
        self::assertArrayNotHasKey('secret', $afterInvoke->header['regions'][0]);

        $nodeA->stop();
        $nodeB->stop();
        $nodeC->stop();
    }

    public function testPanelActionAllowlistScopeRefusalAndQueueFlow(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );
        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);

        MeshApp::register($nodeA, $pStateA, hostId: 'box1');
        $appB = MeshApp::register($nodeB, $pStateB, hostId: 'box2');

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));

        $infoA = (new IpcService($nodeA, $stateA))->start();
        $infoB = (new IpcService($nodeB, $stateB))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));
        $tokB = trim((string) file_get_contents($stateB . DIRECTORY_SEPARATOR . 'ipc-token'));

        // Reject invalid region_id, invalid action, and arbitrary args/commands.
        foreach ([
            ['region_id' => '../ocean', 'action' => 'start'],
            ['region_id' => 'ocean;rm', 'action' => 'start'],
            ['region_id' => str_repeat('a', 65), 'action' => 'start'],
            ['region_id' => 'ocean', 'action' => 'kill'],
            ['region_id' => 'ocean', 'action' => 'update'],
            ['region_id' => 'ocean', 'action' => 'start', 'args' => ['--force']],
            ['region_id' => 'ocean', 'action' => 'start', 'command' => 'whoami'],
            ['region_id' => 'ocean', 'action' => 'start', 'script' => 'gaia_host'],
        ] as $bad) {
            $res = $this->request((int) $infoB['port'], ['op' => 'bsm.panel.action', 'token' => $tokB, ...$bad]);
            self::assertArrayHasKey('error', $res->header, 'expected refusal for ' . json_encode($bad));
        }

        // Local IPC queue flow including wake -> thaw mapping and bsm.reply acceptance.
        $queued = $this->request((int) $infoB['port'], [
            'op' => 'bsm.panel.action',
            'token' => $tokB,
            'region_id' => 'ocean',
            'action' => 'wake',
        ]);
        self::assertTrue($queued->header['ok'] ?? false);
        self::assertTrue($queued->header['queued'] ?? false);
        self::assertSame('wake', $queued->header['action']);
        self::assertSame('ocean', $queued->header['region_id']);
        $reqId = (string) $queued->header['request_id'];

        $next = $this->request((int) $infoB['port'], ['op' => 'bsm.next', 'token' => $tokB, 'timeout_ms' => 500]);
        self::assertTrue($next->header['ok'] ?? false);
        self::assertSame($reqId, $next->header['request']['request_id']);
        self::assertSame(['thaw', '--region', 'ocean'], $next->header['request']['args']);
        self::assertSame('shard_group', $next->header['request']['script']);

        $replied = $this->request((int) $infoB['port'], [
            'op' => 'bsm.reply',
            'token' => $tokB,
            'request_id' => $reqId,
            'ok' => true,
            'exit' => 0,
        ]);
        self::assertTrue($replied->header['ok'] ?? false);

        // Remote bsm.panel.action refused when peer holds only observe.
        $denied = $this->request((int) $infoA['port'], [
            'op' => 'bsm.panel.action',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'region_id' => 'ocean',
            'action' => 'restart',
        ]);
        self::assertArrayHasKey('error', $denied->header);

        // Grant lifecycle scope and verify remote bsm.panel.action queues with trusted scopes.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $remoteQueued = $this->request((int) $infoA['port'], [
            'op' => 'bsm.panel.action',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'region_id' => 'ocean',
            'action' => 'restart',
        ]);
        self::assertTrue($remoteQueued->header['ok'] ?? false);
        self::assertTrue($remoteQueued->header['queued'] ?? false);
        self::assertSame('restart', $remoteQueued->header['action']);

        $remoteNext = $this->request((int) $infoB['port'], ['op' => 'bsm.next', 'token' => $tokB, 'timeout_ms' => 500]);
        self::assertSame($idA->peerId, $remoteNext->header['request']['peer_id']);
        self::assertSame(['restart', '--region', 'ocean'], $remoteNext->header['request']['args']);
        self::assertSame(['observe', 'lifecycle'], $remoteNext->header['request']['scopes']);

        // Direct network call from revoked peer is refused.
        $trustB->revoke($idA->peerId);
        $revoked = $appB->panelActionNetwork(new Frame([
            'op' => 'bsm.panel.action',
            'region_id' => 'ocean',
            'action' => 'stop',
        ]), $idA->peerId);
        self::assertArrayHasKey('error', $revoked->header);

        $nodeA->stop();
        $nodeB->stop();
    }

    public function testStorageSyncMarkerGatingPathTraversalSymlinkAndScopeRefusal(): void
    {
        $loop = Loop::get();
        $storageRoot = $this->tempDir();
        $outsideDir = $this->tempDir();
        mkdir($storageRoot . DIRECTORY_SEPARATOR . 'savestream', 0700, true);
        mkdir($storageRoot . DIRECTORY_SEPARATOR . 'records', 0700, true);
        mkdir($outsideDir, 0700, true);
        file_put_contents($outsideDir . DIRECTORY_SEPARATOR . 'secret.txt', 'outside-secret');

        $payload = str_repeat('chunk-data-', 100);
        file_put_contents($storageRoot . DIRECTORY_SEPARATOR . 'savestream' . DIRECTORY_SEPARATOR . 'a.sav', $payload);
        file_put_contents($storageRoot . DIRECTORY_SEPARATOR . 'savestream' . DIRECTORY_SEPARATOR . 'b.sav', $payload);

        $state = $this->tempDir();
        $node = Node::localOnly(new EnvDoctor([]), $loop);
        $app = MeshApp::register($node, new PersistentNodeState($state), hostId: 'box1', storageRoot: $storageRoot);
        $info = (new IpcService($node, $state))->start();
        $tok = trim((string) file_get_contents($state . DIRECTORY_SEPARATOR . 'ipc-token'));
        $port = (int) $info['port'];

        // savestream enforces save_complete.txt automatically.
        $missingPlan = $this->request($port, [
            'op' => 'bsm.storage.sync',
            'token' => $tok,
            'scope' => 'savestream',
            'direction' => 'plan',
        ]);
        self::assertTrue($missingPlan->header['ok'] ?? false);
        self::assertFalse($missingPlan->header['ready'] ?? true);
        self::assertSame('save_complete.txt', $missingPlan->header['missing_marker']);

        $missingPush = $this->request($port, [
            'op' => 'bsm.storage.sync',
            'token' => $tok,
            'scope' => 'savestream',
            'direction' => 'push',
        ]);
        self::assertFalse($missingPush->header['ok'] ?? true);
        self::assertFalse($missingPush->header['ready'] ?? true);
        self::assertSame('save_complete.txt', $missingPush->header['missing_marker']);

        // Add save_complete.txt and verify SHA-256 chunk planning and dedupe.
        file_put_contents($storageRoot . DIRECTORY_SEPARATOR . 'savestream' . DIRECTORY_SEPARATOR . 'save_complete.txt', 'done');
        $readyPlan = $this->request($port, [
            'op' => 'bsm.storage.sync',
            'token' => $tok,
            'scope' => 'savestream',
            'direction' => 'plan',
        ]);
        self::assertTrue($readyPlan->header['ok'] ?? false);
        self::assertTrue($readyPlan->header['ready'] ?? false);
        self::assertSame(3, $readyPlan->header['files_count']);
        self::assertSame(strlen($payload) * 2 + 4, $readyPlan->header['total_bytes']);
        self::assertSame(strlen($payload), $readyPlan->header['deduped_bytes']);
        self::assertSame(0, $readyPlan->header['bytes_transferred']);
        self::assertStringStartsWith('chk-', (string) $readyPlan->header['checkpoint_id']);
        self::assertSame('measured', $readyPlan->header['provenance']);

        // Stricter custom marker overrides save_complete.txt.
        $customMissing = $this->request($port, [
            'op' => 'bsm.storage.sync',
            'token' => $tok,
            'scope' => 'savestream',
            'direction' => 'plan',
            'required_marker' => 'verified.ok',
        ]);
        self::assertFalse($customMissing->header['ready'] ?? true);
        self::assertSame('verified.ok', $customMissing->header['missing_marker']);

        // Reject invalid scope, direction, rel_path traversal, absolute path, and backslash.
        foreach ([
            ['scope' => 'secrets', 'direction' => 'plan'],
            ['scope' => 'records', 'direction' => 'delete'],
            ['scope' => 'records', 'direction' => 'plan', 'rel_path' => '../outside'],
            ['scope' => 'records', 'direction' => 'plan', 'rel_path' => 'sub/../../outside'],
            ['scope' => 'records', 'direction' => 'plan', 'rel_path' => '/etc/passwd'],
            ['scope' => 'records', 'direction' => 'plan', 'rel_path' => 'C:/windows/win.ini'],
            ['scope' => 'records', 'direction' => 'plan', 'rel_path' => 'a\\b'],
            ['scope' => 'records', 'direction' => 'plan', 'required_marker' => '../evil'],
            ['scope' => 'records', 'direction' => 'plan', 'checkpoint_id' => '../bad'],
        ] as $bad) {
            $res = $this->request($port, ['op' => 'bsm.storage.sync', 'token' => $tok, ...$bad]);
            self::assertArrayHasKey('error', $res->header, 'expected refusal for ' . json_encode($bad));
        }

        // Symlink inside scope dir is rejected.
        $linkPath = $storageRoot . DIRECTORY_SEPARATOR . 'records' . DIRECTORY_SEPARATOR . 'escape.txt';
        if (@symlink($outsideDir . DIRECTORY_SEPARATOR . 'secret.txt', $linkPath)) {
            $symRes = $this->request($port, [
                'op' => 'bsm.storage.sync',
                'token' => $tok,
                'scope' => 'records',
                'direction' => 'plan',
                'rel_path' => 'escape.txt',
            ]);
            self::assertArrayHasKey('error', $symRes->header);
            $symScan = $this->request($port, [
                'op' => 'bsm.storage.sync',
                'token' => $tok,
                'scope' => 'records',
                'direction' => 'plan',
            ]);
            self::assertArrayHasKey('error', $symScan->header);
        }

        // R3 control scope check.
        $peerId = DeviceIdentity::generate();
        $node->trustStore->trust($peerId->publicKey, 'obs-only', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $deniedNet = $app->storageSyncNetwork(new Frame([
            'op' => 'bsm.storage.sync',
            'scope' => 'savestream',
            'direction' => 'plan',
        ]), $peerId->peerId);
        self::assertArrayHasKey('error', $deniedNet->header);

        $node->trustStore->trust($peerId->publicKey, 'ctrl-peer', [CapabilityScope::Control]);
        $allowedNet = $app->storageSyncNetwork(new Frame([
            'op' => 'bsm.storage.sync',
            'scope' => 'savestream',
            'direction' => 'plan',
        ]), $peerId->peerId);
        self::assertTrue($allowedNet->header['ok'] ?? false);
        self::assertTrue($allowedNet->header['ready'] ?? false);

        // Verify custom storage sync handler delegation and automatic save_complete.txt marker.
        $seenParams = null;
        $handlerState = $this->tempDir();
        $handlerNode = Node::localOnly(new EnvDoctor([]), $loop);
        $handlerApp = MeshApp::register(
            $handlerNode,
            new PersistentNodeState($handlerState),
            storageSyncHandler: static function (array $params) use (&$seenParams): array {
                $seenParams = $params;

                return [
                    'ok' => true,
                    'ready' => true,
                    'checkpoint_id' => 'chk-handler-1',
                    'files_count' => 2,
                    'total_bytes' => 512,
                    'bytes_transferred' => 256,
                    'deduped_bytes' => 256,
                    'provenance' => 'simulated',
                ];
            },
            storageRoot: $storageRoot,
        );
        $delegated = $handlerApp->storageSyncIpc(new Frame([
            'op' => 'bsm.storage.sync',
            'scope' => 'savestream',
            'direction' => 'push',
            'target_peer' => 'peer-box2',
        ]));
        self::assertTrue($delegated->header['ok'] ?? false);
        self::assertSame('chk-handler-1', $delegated->header['checkpoint_id']);
        self::assertSame('save_complete.txt', $seenParams['required_marker'] ?? null);
        self::assertSame('peer-box2', $seenParams['target_peer'] ?? null);

        $node->stop();
        $handlerNode->stop();
    }

    public function testBuildDelegateAllowlistScopeRefusalAndHandler(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe, CapabilityScope::Control]);
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );

        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);

        $seenBuild = null;
        MeshApp::register($nodeA, $pStateA, hostId: 'box1');
        $appB = MeshApp::register(
            $nodeB,
            $pStateB,
            hostId: 'box2',
            buildDelegateHandler: static function (array $params) use (&$seenBuild): array {
                $seenBuild = $params;

                return [
                    'ok' => true,
                    'status' => 'completed',
                    'provenance' => 'simulated',
                ];
            },
        );

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));

        $infoA = (new IpcService($nodeA, $stateA))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));

        // Reject bad project, target, artifacts_scope, and arbitrary command/flag/path fields.
        foreach ([
            ['project' => '../civ13', 'target' => 'release'],
            ['project' => 'civ13;rm', 'target' => 'release'],
            ['project' => str_repeat('p', 65), 'target' => 'release'],
            ['project' => 'civ13', 'target' => 'dir/sub'],
            ['project' => 'civ13', 'target' => 'release', 'artifacts_scope' => 'records'],
            ['project' => 'civ13', 'target' => 'release', 'command' => 'dm.exe'],
            ['project' => 'civ13', 'target' => 'release', 'flags' => ['-v']],
            ['project' => 'civ13', 'target' => 'release', 'path' => '/tmp/evil'],
            ['project' => 'civ13', 'target' => 'release', 'args' => ['--force']],
            ['project' => 'civ13', 'target' => 'release', 'shell' => 'sh'],
            ['project' => 'civ13', 'target' => 'release', 'env' => ['A' => 'B']],
        ] as $bad) {
            $res = $this->request((int) $infoA['port'], ['op' => 'bsm.build.delegate', 'token' => $tokA, ...$bad]);
            self::assertArrayHasKey('error', $res->header, 'expected refusal for ' . json_encode($bad));
        }

        // Local queue flow when no build handler is configured.
        $queued = $this->request((int) $infoA['port'], [
            'op' => 'bsm.build.delegate',
            'token' => $tokA,
            'project' => 'civ13',
            'target' => 'main-win',
        ]);
        self::assertTrue($queued->header['ok'] ?? false);
        self::assertStringStartsWith('bld-', (string) $queued->header['job_id']);
        self::assertSame('civ13', $queued->header['project']);
        self::assertSame('main-win', $queued->header['target']);
        self::assertSame('queued', $queued->header['status']);
        self::assertSame('builds', $queued->header['artifacts_scope']);
        self::assertSame('untested', $queued->header['provenance']);

        // Remote bsm.build.delegate refused when peer lacks control scope.
        $denied = $this->request((int) $infoA['port'], [
            'op' => 'bsm.build.delegate',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'project' => 'civ13',
            'target' => 'main-win',
        ]);
        self::assertArrayHasKey('error', $denied->header);

        // Grant control scope and verify R3 encrypted delegation invokes node B handler.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Control]);
        $completed = $this->request((int) $infoA['port'], [
            'op' => 'bsm.build.delegate',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'project' => 'civ13',
            'target' => 'main-win',
            'artifacts_scope' => 'builds',
        ]);
        self::assertTrue($completed->header['ok'] ?? false);
        self::assertSame('completed', $completed->header['status']);
        self::assertSame('builds', $completed->header['artifacts_scope']);
        self::assertSame('simulated', $completed->header['provenance']);
        self::assertSame('civ13', $seenBuild['project'] ?? null);
        self::assertSame('main-win', $seenBuild['target'] ?? null);
        self::assertSame($idA->peerId, $seenBuild['source_peer_id'] ?? null);

        // Revoked peer refused directly on network handler.
        $trustB->revoke($idA->peerId);
        $revoked = $appB->buildDelegateNetwork(new Frame([
            'op' => 'bsm.build.delegate',
            'project' => 'civ13',
            'target' => 'main-win',
        ]), $idA->peerId);
        self::assertArrayHasKey('error', $revoked->header);

        $nodeA->stop();
        $nodeB->stop();
    }

    public function testBuildJobLifecycleWithFallbackAndJobManager(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe, CapabilityScope::Control]);
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );

        // Node A has NO JobManager attached (exercises in-memory $queuedBuildJobs fallback).
        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        // Node B has a Rigmesh JobManager attached (when available) + custom handler for failure & truncation cases.
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);
        $jobManager = null;
        if (class_exists(\Valgorithms\Rigmesh\Jobs\JobManager::class) && method_exists($nodeB, 'configureJobManager')) {
            $jobManager = new \Valgorithms\Rigmesh\Jobs\JobManager();
            $nodeB->configureJobManager($jobManager);
        }

        MeshApp::register($nodeA, $pStateA, hostId: 'box1');
        $appB = MeshApp::register(
            $nodeB,
            $pStateB,
            hostId: 'box2',
            buildDelegateHandler: static function (array $params): array {
                if ($params['target'] === 'fail') {
                    return [
                        'ok' => false,
                        'status' => 'queued',
                        'error' => "compile error\nwith newline",
                        'logs' => array_map(static fn (int $i): string => "line {$i}", range(1, 210)),
                        'provenance' => 'simulated',
                    ];
                }
                if ($params['target'] === 'done') {
                    return [
                        'ok' => true,
                        'status' => 'completed',
                        'logs' => ['build finished'],
                        'provenance' => 'simulated',
                    ];
                }

                return [
                    'ok' => true,
                    'status' => 'queued',
                    'logs' => ['queued by handler'],
                    'provenance' => 'simulated',
                ];
            },
        );

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));
        $infoA = (new IpcService($nodeA, $stateA))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));
        $portA = (int) $infoA['port'];

        // 1. Fallback map lifecycle on nodeA.
        $queued = $this->request($portA, [
            'op' => 'bsm.build.delegate',
            'token' => $tokA,
            'project' => 'civ13',
            'target' => 'nightly',
        ]);
        self::assertTrue($queued->header['ok'] ?? false);
        $fallbackJobId = (string) $queued->header['job_id'];

        $status = $this->request($portA, [
            'op' => 'bsm.build.status',
            'token' => $tokA,
            'job_id' => $fallbackJobId,
        ]);
        self::assertTrue($status->header['ok'] ?? false);
        self::assertSame($fallbackJobId, $status->header['job_id']);
        self::assertSame('civ13', $status->header['project']);
        self::assertSame('nightly', $status->header['target']);
        self::assertSame('queued', $status->header['state']);
        self::assertSame('builds', $status->header['artifacts_scope']);
        self::assertIsInt($status->header['updated_at_unix']);
        self::assertSame('untested', $status->header['provenance']);

        $logs = $this->request($portA, [
            'op' => 'bsm.build.logs',
            'token' => $tokA,
            'job_id' => $fallbackJobId,
            'limit' => 10,
        ]);
        self::assertTrue($logs->header['ok'] ?? false);
        self::assertSame('queued', $logs->header['state']);
        self::assertCount(1, $logs->header['lines']);
        self::assertFalse($logs->header['truncated']);

        $canceled = $this->request($portA, [
            'op' => 'bsm.build.cancel',
            'token' => $tokA,
            'job_id' => $fallbackJobId,
        ]);
        self::assertTrue($canceled->header['ok'] ?? false);
        self::assertSame('canceled', $canceled->header['state']);
        self::assertTrue($canceled->header['canceled']);

        $canceledAgain = $this->request($portA, [
            'op' => 'bsm.build.cancel',
            'token' => $tokA,
            'job_id' => $fallbackJobId,
        ]);
        self::assertTrue($canceledAgain->header['ok'] ?? false);
        self::assertSame('canceled', $canceledAgain->header['state']);
        self::assertFalse($canceledAgain->header['canceled']);

        $afterCancel = $this->request($portA, [
            'op' => 'bsm.build.status',
            'token' => $tokA,
            'job_id' => $fallbackJobId,
        ]);
        self::assertSame('canceled', $afterCancel->header['state']);

        // Reject invalid job IDs, unknown job IDs, and invalid limit.
        foreach (['../bad', '..', '.', 'bad id', str_repeat('a', 65), ''] as $badId) {
            foreach (['bsm.build.status', 'bsm.build.logs', 'bsm.build.cancel'] as $op) {
                $bad = $this->request($portA, ['op' => $op, 'token' => $tokA, 'job_id' => $badId]);
                self::assertFalse($bad->header['ok'] ?? true, "expected {$op} refusal for job_id={$badId}");
            }
        }
        foreach (['bsm.build.status', 'bsm.build.logs', 'bsm.build.cancel'] as $op) {
            $missing = $this->request($portA, ['op' => $op, 'token' => $tokA, 'job_id' => 'bld-missing000']);
            self::assertFalse($missing->header['ok'] ?? true, "expected {$op} unknown job refusal");
        }
        $badLimit = $this->request($portA, ['op' => 'bsm.build.logs', 'token' => $tokA, 'job_id' => $fallbackJobId, 'limit' => 'ten']);
        self::assertFalse($badLimit->header['ok'] ?? true);

        // 2. JobManager-backed remote lifecycle & R3 scope checks on nodeB.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Control]);
        $remoteQueued = $this->request($portA, [
            'op' => 'bsm.build.delegate',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'project' => 'civ13',
            'target' => 'release',
        ]);
        self::assertTrue($remoteQueued->header['ok'] ?? false);
        $remoteJobId = (string) $remoteQueued->header['job_id'];
        if ($jobManager !== null) {
            self::assertNotNull($jobManager->status($remoteJobId));
        }

        $remoteFailed = $this->request($portA, [
            'op' => 'bsm.build.delegate',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'project' => 'civ13',
            'target' => 'fail',
        ]);
        self::assertFalse($remoteFailed->header['ok'] ?? true);
        // TcpTransportClient rejects frames containing 'error', so invoke directly to capture the failed job_id for status/log tests.
        $directFailed = $appB->buildDelegateNetwork(new Frame([
            'op' => 'bsm.build.delegate',
            'project' => 'civ13',
            'target' => 'fail',
        ]), $idA->peerId);
        self::assertFalse($directFailed->header['ok'] ?? true);
        $failedJobId = (string) $directFailed->header['job_id'];

        $remoteDone = $this->request($portA, [
            'op' => 'bsm.build.delegate',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'project' => 'civ13',
            'target' => 'done',
        ]);
        self::assertTrue($remoteDone->header['ok'] ?? false);
        $doneJobId = (string) $remoteDone->header['job_id'];

        // Observe-only peer can query status/logs, cannot cancel.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe]);
        $failStatus = $this->request($portA, [
            'op' => 'bsm.build.status',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'job_id' => $failedJobId,
        ]);
        self::assertTrue($failStatus->header['ok'] ?? false);
        self::assertSame('failed', $failStatus->header['state']);
        self::assertArrayHasKey('error_summary', $failStatus->header);
        self::assertSame('compile error with newline', $failStatus->header['error_summary']);

        $truncLogs = $this->request($portA, [
            'op' => 'bsm.build.logs',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'job_id' => $failedJobId,
            'limit' => 5,
        ]);
        self::assertTrue($truncLogs->header['ok'] ?? false);
        self::assertCount(5, $truncLogs->header['lines']);
        self::assertTrue($truncLogs->header['truncated']);
        self::assertSame('line 210', $truncLogs->header['lines'][4]);

        $cancelDenied = $this->request($portA, [
            'op' => 'bsm.build.cancel',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'job_id' => $remoteJobId,
        ]);
        self::assertFalse($cancelDenied->header['ok'] ?? true);

        // Non-build JobManager job is invisible to bsm.build.*.
        if ($jobManager !== null) {
            $otherJob = $jobManager->submit('other.workload', ['foo' => 'bar'], 'oth-1234');
            foreach (['bsm.build.status', 'bsm.build.logs', 'bsm.build.cancel'] as $op) {
                $refused = $this->request($portA, [
                    'op' => $op,
                    'token' => $tokA,
                    'peer' => $idB->peerId,
                    'job_id' => $otherJob['job_id'],
                ]);
                self::assertFalse($refused->header['ok'] ?? true, "non-build job must be refused on {$op}");
            }
        }

        // Without observe scope, bsm.build.status and bsm.build.logs are refused.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Lifecycle]);
        self::assertFalse($this->request($portA, [
            'op' => 'bsm.build.status',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'job_id' => $remoteJobId,
        ])->header['ok'] ?? true);
        self::assertFalse($this->request($portA, [
            'op' => 'bsm.build.logs',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'job_id' => $remoteJobId,
        ])->header['ok'] ?? true);

        // With control scope, remote cancel succeeds on queued job and reports canceled=false on succeeded job.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Control]);
        $remoteCanceled = $this->request($portA, [
            'op' => 'bsm.build.cancel',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'job_id' => $remoteJobId,
        ]);
        self::assertTrue($remoteCanceled->header['ok'] ?? false);
        self::assertSame('canceled', $remoteCanceled->header['state']);
        self::assertTrue($remoteCanceled->header['canceled']);

        $cancelDone = $this->request($portA, [
            'op' => 'bsm.build.cancel',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'job_id' => $doneJobId,
        ]);
        self::assertTrue($cancelDone->header['ok'] ?? false);
        self::assertSame('succeeded', $cancelDone->header['state']);
        self::assertFalse($cancelDone->header['canceled']);

        // Direct revoked peer check.
        $trustB->revoke($idA->peerId);
        self::assertFalse($appB->buildStatusNetwork(new Frame(['op' => 'bsm.build.status', 'job_id' => $remoteJobId]), $idA->peerId)->header['ok'] ?? true);
        self::assertFalse($appB->buildLogsNetwork(new Frame(['op' => 'bsm.build.logs', 'job_id' => $remoteJobId]), $idA->peerId)->header['ok'] ?? true);
        self::assertFalse($appB->buildCancelNetwork(new Frame(['op' => 'bsm.build.cancel', 'job_id' => $remoteJobId]), $idA->peerId)->header['ok'] ?? true);

        $nodeA->stop();
        $nodeB->stop();
    }

    public function testSidecarDelegateAllowlistCapablePeerAndFallback(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $pStateB->saveVerifiedFeatures(['node22_devtools', 'ai_router']);
        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe, CapabilityScope::Control]);
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Control]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );

        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);

        $png = "\x89PNG\x0d\x0a\x1a\x0a\x01\x02\x03";
        MeshApp::register($nodeA, $pStateA, hostId: 'box1');
        $appB = MeshApp::register(
            $nodeB,
            $pStateB,
            hostId: 'box2',
            sidecarDelegateHandler: static function (string $targetOp, array $args, string $payload) use ($png): Frame|array {
                if ($targetOp === 'render.view') {
                    return new Frame(['ok' => true, 'bytes_in' => strlen($payload), 'provenance' => 'simulated'], $png);
                }

                return ['ok' => true, 'text' => 'translated:' . (string) ($args['text'] ?? ''), 'provenance' => 'simulated'];
            },
        );

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));

        $infoA = (new IpcService($nodeA, $stateA))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));

        // Disallowed ops, forbidden arg keys, and invalid required_features are rejected.
        foreach ([
            ['target_op' => 'shell.exec'],
            ['target_op' => 'bsm.invoke'],
            ['target_op' => ''],
            ['target_op' => 'ai.translate', 'args' => ['command' => 'whoami']],
            ['target_op' => 'ai.translate', 'args' => ['path' => '/etc/passwd']],
            ['target_op' => 'render.view', 'required_features' => ['../bad']],
            ['target_op' => 'render.view', 'required_features' => ['bad feature']],
            ['target_op' => 'render.view', 'required_features' => array_map(static fn (int $i): string => 'f' . $i, range(0, 16))],
        ] as $bad) {
            $res = $this->request((int) $infoA['port'], ['op' => 'bsm.delegate', 'token' => $tokA, ...$bad]);
            self::assertArrayHasKey('error', $res->header, 'expected refusal for ' . json_encode($bad));
        }

        // No local handler and no peer advertising node22_devtools fails fast with no_capable_peer.
        $noPeer = $this->request((int) $infoA['port'], [
            'op' => 'bsm.delegate',
            'token' => $tokA,
            'target_op' => 'render.view',
            'required_features' => ['node22_devtools'],
        ]);
        self::assertFalse($noPeer->header['ok'] ?? true);
        self::assertTrue($noPeer->header['no_capable_peer'] ?? false);

        // Register nodeB in nodeA's peerDirectory with node22_devtools and ai_router.
        $dummyTransport = new class implements TransportInterface {
            public function name(): string
            {
                return 'stub';
            }

            public function linkInfo(): LinkInfo
            {
                return new LinkInfo(kind: 'tcp');
            }

            public function sendFrame(Frame $frame): PromiseInterface
            {
                return resolve(new Frame(['error' => 'unused']));
            }

            public function close(): void
            {
            }
        };
        $nodeA->peerDirectory->registerPeer(
            new NodeCapabilityProfile(
                peerId: $idB->peerId,
                label: 'box2',
                features: ['node22_devtools', 'ai_router'],
                offeredScopes: [CapabilityScope::Control],
                healthy: true,
            ),
            $dummyTransport,
        );

        // Auto-select capable peer for render.view with binary payload round-trip.
        $dump = '{"region":[1,1,1,1,1],"icon_size":32,"appearances":[],"icons":[],"cells":[]}';
        $rendered = $this->request((int) $infoA['port'], [
            'op' => 'bsm.delegate',
            'token' => $tokA,
            'target_op' => 'render.view',
            'args' => ['format' => 'png'],
            'required_features' => ['node22_devtools'],
        ], $dump);
        self::assertTrue($rendered->header['ok'] ?? false);
        self::assertSame(strlen($dump), $rendered->header['bytes_in']);
        self::assertSame($png, $rendered->payload);

        // Auto-select capable peer for ai.translate.
        $translated = $this->request((int) $infoA['port'], [
            'op' => 'bsm.delegate',
            'token' => $tokA,
            'target_op' => 'ai.translate',
            'args' => ['text' => 'hello', 'source_lang' => 'en', 'target_lang' => 'es'],
            'required_features' => ['ai_router'],
        ]);
        self::assertTrue($translated->header['ok'] ?? false);
        self::assertSame('translated:hello', $translated->header['text']);

        // Missing edge_translator capability still fails fast with no_capable_peer.
        $noEdge = $this->request((int) $infoA['port'], [
            'op' => 'bsm.delegate',
            'token' => $tokA,
            'target_op' => 'edge.translate',
            'required_features' => ['edge_translator'],
        ]);
        self::assertFalse($noEdge->header['ok'] ?? true);
        self::assertTrue($noEdge->header['no_capable_peer'] ?? false);

        // Without control scope, R3 bsm.delegate is refused.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $scopeDenied = $this->request((int) $infoA['port'], [
            'op' => 'bsm.delegate',
            'token' => $tokA,
            'target_op' => 'ai.translate',
            'required_features' => ['ai_router'],
        ]);
        self::assertArrayHasKey('error', $scopeDenied->header);

        // Direct call on nodeB with missing local feature signals no_capable_peer.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Control]);
        $missingFeature = $appB->delegateNetwork(new Frame([
            'op' => 'bsm.delegate',
            'target_op' => 'edge.translate',
            'required_features' => ['edge_translator'],
        ]), $idA->peerId);
        self::assertFalse($missingFeature->header['ok'] ?? true);
        self::assertTrue($missingFeature->header['no_capable_peer'] ?? false);

        $nodeA->stop();
        $nodeB->stop();
    }

    public function testNetworkHelloAndEstopAuthAndConfirmation(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);
        $appB = MeshApp::register($nodeB, $pStateB, hostId: 'box2');
        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported op']), '127.0.0.1:0');
        $endpointB = 'tcp://' . substr($netB, 6);

        $sendNet = static function (array $header) use ($endpointB, $idA, $trustA, $loop): Frame {
            $client = new TcpTransportClient($endpointB, $idA, $trustA, 5.0, $loop);
            $reply = null;
            $error = null;
            $timer = $loop->addTimer(5.0, static fn () => $loop->stop());
            $client->sendFrame(new Frame($header))->then(
                static function (Frame $r) use (&$reply, $loop): void {
                    $reply = $r;
                    $loop->stop();
                },
                static function (\Throwable $e) use (&$error, $loop): void {
                    $error = $e;
                    $loop->stop();
                },
            );
            $loop->run();
            $loop->cancelTimer($timer);

            return $reply ?? new Frame(['error' => $error?->getMessage() ?? 'no reply']);
        };

        // bsm.hello works with observe scope.
        $hello = $sendNet(['op' => 'bsm.hello']);
        self::assertTrue($hello->header['ok'] ?? false);
        self::assertSame(MeshApp::SCHEMA, $hello->header['schema']);
        self::assertSame(MeshApp::VERSION, $hello->header['version']);
        self::assertSame($idB->peerId, $hello->header['peer_id']);
        self::assertSame(PHP_VERSION, $hello->header['php_version']);
        self::assertTrue($hello->header['network_exposed']);

        // Queue a panel action on nodeB so we can verify rejected estops do NOT clear it.
        $queued = $appB->panelActionNetwork(new Frame([
            'op' => 'bsm.panel.action',
            'region_id' => 'ocean',
            'action' => 'start',
        ]), $idA->peerId);
        self::assertArrayHasKey('error', $queued->header, 'observe-only peer cannot queue panel action');

        // Without lifecycle scope, bsm.estop is refused even when confirmed with a valid receipt_id.
        $estopNoScope = $sendNet([
            'op' => 'bsm.estop',
            'confirmed' => true,
            'receipt_id' => 'rcpt_12345678',
            'reason' => 'should fail',
        ]);
        self::assertArrayHasKey('error', $estopNoScope->header);
        self::assertFalse($nodeB->policy->isEmergencyStopped());

        // With lifecycle scope only (no observe), bsm.hello is refused.
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Lifecycle]);
        $helloNoScope = $sendNet(['op' => 'bsm.hello']);
        self::assertArrayHasKey('error', $helloNoScope->header);

        // Queue an action on nodeB while nodeA holds lifecycle scope.
        $queued = $appB->panelActionNetwork(new Frame([
            'op' => 'bsm.panel.action',
            'region_id' => 'ocean',
            'action' => 'start',
        ]), $idA->peerId);
        self::assertTrue($queued->header['ok'] ?? false);

        // Unconfirmed or malformed receipt_id bsm.estop calls are refused without triggering estop.
        foreach ([
            ['op' => 'bsm.estop'],
            ['op' => 'bsm.estop', 'confirmed' => false, 'receipt_id' => 'rcpt_12345678'],
            ['op' => 'bsm.estop', 'confirmed' => 'true', 'receipt_id' => 'rcpt_12345678'],
            ['op' => 'bsm.estop', 'confirmed' => 1, 'receipt_id' => 'rcpt_12345678'],
            ['op' => 'bsm.estop', 'confirmed' => true],
            ['op' => 'bsm.estop', 'confirmed' => true, 'receipt_id' => ''],
            ['op' => 'bsm.estop', 'confirmed' => true, 'receipt_id' => 'short7'],
            ['op' => 'bsm.estop', 'confirmed' => true, 'receipt_id' => str_repeat('a', 65)],
            ['op' => 'bsm.estop', 'confirmed' => true, 'receipt_id' => 'bad id 12'],
            ['op' => 'bsm.estop', 'confirmed' => true, 'receipt_id' => 'bad/id_12'],
        ] as $bad) {
            $res = $sendNet($bad);
            self::assertArrayHasKey('error', $res->header, 'expected refusal for ' . json_encode($bad));
            self::assertFalse($nodeB->policy->isEmergencyStopped());
        }

        // Valid authorized + confirmed bsm.estop succeeds and drains queued actions.
        $estopOk = $sendNet([
            'op' => 'bsm.estop',
            'confirmed' => true,
            'receipt_id' => 'rcpt_12345678',
            'reason' => 'android operator stop',
        ]);
        self::assertTrue($estopOk->header['ok'] ?? false);
        self::assertTrue($estopOk->header['emergency_stopped'] ?? false);
        self::assertSame('android operator stop', $estopOk->header['reason']);
        self::assertTrue($nodeB->policy->isEmergencyStopped());

        $nextAfter = null;
        $timer = $loop->addTimer(1.0, static fn () => $loop->stop());
        $appB->next(new Frame(['op' => 'bsm.next', 'timeout_ms' => 100]))->then(static function (Frame $r) use (&$nextAfter, $loop): void {
            $nextAfter = $r;
            $loop->stop();
        });
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertNull($nextAfter?->header['request'] ?? null, 'estop must clear queued actions');

        // Revoked peer refused on direct network handlers.
        $trustB->revoke($idA->peerId);
        $helloRevoked = null;
        $timer = $loop->addTimer(1.0, static fn () => $loop->stop());
        $appB->helloNetwork(new Frame(['op' => 'bsm.hello']), $idA->peerId)->then(static function (Frame $r) use (&$helloRevoked, $loop): void {
            $helloRevoked = $r;
            $loop->stop();
        });
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertArrayHasKey('error', $helloRevoked?->header ?? []);
        self::assertArrayHasKey('error', $appB->estopNetwork(new Frame([
            'op' => 'bsm.estop',
            'confirmed' => true,
            'receipt_id' => 'rcpt_12345678',
        ]), $idA->peerId)->header);

        $nodeB->stop();
    }

    public function testPanelDualRunStateAndPeerIdForwardingPrecedence(): void
    {
        $loop = Loop::get();
        $stateA = $this->tempDir();
        $stateB = $this->tempDir();
        $stateC = $this->tempDir();
        $pStateA = new PersistentNodeState($stateA);
        $pStateB = new PersistentNodeState($stateB);
        $pStateC = new PersistentNodeState($stateC);
        $idA = $pStateA->loadOrCreateIdentity();
        $idB = $pStateB->loadOrCreateIdentity();
        $idC = $pStateC->loadOrCreateIdentity();

        $trustA = new TrustStore();
        $trustA->trust($idB->publicKey, 'node-b', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $trustA->trust($idC->publicKey, 'node-c', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $trustB = new TrustStore();
        $trustB->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);
        $trustC = new TrustStore();
        $trustC->trust($idA->publicKey, 'node-a', [CapabilityScope::Observe, CapabilityScope::Lifecycle]);

        $policy = new SharePolicy(
            networkEnabled: true,
            enabledScopes: [CapabilityScope::Observe, CapabilityScope::Lifecycle, CapabilityScope::Control],
        );
        $nodeA = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idA, trustStore: $trustA, policy: $policy);
        $nodeB = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idB, trustStore: $trustB, policy: $policy);
        $nodeC = new Node(new EnvDoctor([]), new HardwareRegistry([new PhpCpuBackend()]), loop: $loop, identity: $idC, trustStore: $trustC, policy: $policy);

        MeshApp::register($nodeA, $pStateA, hostId: 'box1');
        $appB = MeshApp::register(
            $nodeB,
            $pStateB,
            hostId: 'box2',
            panelSnapshotProvider: static fn (): array => [
                'regions' => [
                    ['id' => 'ocean', 'run' => 'AWAKE', 'players' => 2],
                    ['id' => 'desert', 'state' => 'ASLEEP', 'players' => 0],
                    ['id' => 'arctic', 'run' => 'awake', 'state' => 'stopped', 'players' => 1],
                ],
                'provenance' => 'simulated',
            ],
        );
        MeshApp::register(
            $nodeC,
            $pStateC,
            hostId: 'box3',
            panelSnapshotProvider: static fn (): array => [
                'regions' => [['id' => 'volcano', 'run' => 'stopped', 'players' => 0]],
                'provenance' => 'simulated',
            ],
        );

        $netB = $nodeB->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $netC = $nodeC->startNetworkListener(static fn (Frame $f): Frame => new Frame(['error' => 'unsupported']), '127.0.0.1:0');
        $pStateA->savePeerEndpoint($idB->peerId, substr($netB, 6));
        $pStateA->savePeerEndpoint($idC->peerId, substr($netC, 6));

        $infoA = (new IpcService($nodeA, $stateA))->start();
        $tokA = trim((string) file_get_contents($stateA . DIRECTORY_SEPARATOR . 'ipc-token'));
        $portA = (int) $infoA['port'];

        // Forward with peer_id and confirm both run and state are emitted with run taking precedence.
        $snapViaPeerId = $this->request($portA, [
            'op' => 'bsm.panel.snapshot',
            'token' => $tokA,
            'peer_id' => $idB->peerId,
        ]);
        self::assertTrue($snapViaPeerId->header['ok'] ?? false);
        self::assertSame('box2', $snapViaPeerId->header['host_id']);
        $regions = $snapViaPeerId->header['regions'];
        self::assertSame('awake', $regions[0]['run']);
        self::assertSame('awake', $regions[0]['state']);
        self::assertSame('asleep', $regions[1]['run']);
        self::assertSame('asleep', $regions[1]['state']);
        self::assertSame('awake', $regions[2]['run']);
        self::assertSame('awake', $regions[2]['state']);

        // peer takes precedence over peer_id on both metrics and panel snapshot.
        $snapPrecedence = $this->request($portA, [
            'op' => 'bsm.panel.snapshot',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'peer_id' => $idC->peerId,
        ]);
        self::assertSame('box2', $snapPrecedence->header['host_id']);

        $metricsViaPeerId = $this->request($portA, [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer_id' => $idB->peerId,
        ]);
        self::assertSame('box2', $metricsViaPeerId->header['host_id']);

        $metricsPrecedence = $this->request($portA, [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer' => $idB->peerId,
            'peer_id' => $idC->peerId,
        ]);
        self::assertSame('box2', $metricsPrecedence->header['host_id']);

        // Invalid peer must NOT silently fall back to peer_id.
        $invalidPeerPrecedence = $this->request($portA, [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer' => '../bad',
            'peer_id' => $idB->peerId,
        ]);
        self::assertArrayHasKey('error', $invalidPeerPrecedence->header);

        // Empty peer falls back to peer_id.
        $emptyPeerFallback = $this->request($portA, [
            'op' => 'bsm.metrics',
            'token' => $tokA,
            'peer' => '',
            'peer_id' => $idB->peerId,
        ]);
        self::assertTrue($emptyPeerFallback->header['ok'] ?? false);
        self::assertSame('box2', $emptyPeerFallback->header['host_id']);

        // bsm.panel.action forwards via peer_id and enforces RECEIPT_ID_PATTERN on queued receipt_id.
        $actOk = $this->request($portA, [
            'op' => 'bsm.panel.action',
            'token' => $tokA,
            'peer_id' => $idB->peerId,
            'region_id' => 'ocean',
            'action' => 'stop',
            'confirmed' => true,
            'receipt_id' => 'rcpt_12345678',
        ]);
        self::assertTrue($actOk->header['ok'] ?? false);
        self::assertTrue($actOk->header['queued'] ?? false);

        $nextOk = null;
        $timer = $loop->addTimer(1.0, static fn () => $loop->stop());
        $appB->next(new Frame(['op' => 'bsm.next', 'timeout_ms' => 200]))->then(static function (Frame $r) use (&$nextOk, $loop): void {
            $nextOk = $r;
            $loop->stop();
        });
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertTrue($nextOk?->header['request']['confirmed'] ?? false);
        self::assertSame('rcpt_12345678', $nextOk?->header['request']['receipt_id'] ?? null);

        $actShortReceipt = $this->request($portA, [
            'op' => 'bsm.panel.action',
            'token' => $tokA,
            'peer_id' => $idB->peerId,
            'region_id' => 'ocean',
            'action' => 'stop',
            'confirmed' => true,
            'receipt_id' => 'short',
        ]);
        self::assertTrue($actShortReceipt->header['ok'] ?? false);

        $nextShort = null;
        $timer = $loop->addTimer(1.0, static fn () => $loop->stop());
        $appB->next(new Frame(['op' => 'bsm.next', 'timeout_ms' => 200]))->then(static function (Frame $r) use (&$nextShort, $loop): void {
            $nextShort = $r;
            $loop->stop();
        });
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertArrayNotHasKey('receipt_id', $nextShort?->header['request'] ?? []);

        $nodeA->stop();
        $nodeB->stop();
        $nodeC->stop();
    }

    private function tempDir(): string
    {
        $dir = sys_get_temp_dir() . DIRECTORY_SEPARATOR . 'bsm-mesh-test-' . bin2hex(random_bytes(6));
        $this->dirs[] = $dir;

        return $dir;
    }

    /**
     * @param array<string, mixed> $header
     */
    private function request(int $port, array $header, string $payload = ''): Frame
    {
        $loop = Loop::get();
        $codec = new FrameCodec();
        $reply = null;
        $client = new Connector(['dns' => false], $loop);
        $client->connect('127.0.0.1:' . $port)->then(static function ($conn) use ($codec, $header, $payload, &$reply, $loop): void {
            $buffer = '';
            $conn->on('data', static function (string $chunk) use (&$buffer, $codec, &$reply, $loop): void {
                $buffer .= $chunk;
                $frames = $codec->drain($buffer);
                if ($frames !== []) {
                    $reply = $frames[0];
                    $loop->stop();
                }
            });
            $conn->write($codec->encode(new Frame($header, $payload)));
        });
        $timer = $loop->addTimer(5.0, static fn () => $loop->stop());
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertInstanceOf(Frame::class, $reply, 'node did not reply');

        return $reply;
    }
}
