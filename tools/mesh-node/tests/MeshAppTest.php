<?php

declare(strict_types=1);

namespace Valzargaming\BsmMesh\Tests;

use PHPUnit\Framework\TestCase;
use React\EventLoop\Loop;
use React\Socket\ConnectionInterface;
use React\Socket\Connector;
use React\Socket\SocketServer;
use Valgorithms\Rigmesh\Env\EnvDoctor;
use Valgorithms\Rigmesh\Hardware\Backend\PhpCpuBackend;
use Valgorithms\Rigmesh\Hardware\HardwareRegistry;
use Valgorithms\Rigmesh\Node;
use Valgorithms\Rigmesh\PersistentNodeState;
use Valgorithms\Rigmesh\Protocol\Enum\CapabilityScope;
use Valgorithms\Rigmesh\Protocol\Framing\Frame;
use Valgorithms\Rigmesh\Protocol\Framing\FrameCodec;
use Valgorithms\Rigmesh\Security\DeviceIdentity;
use Valgorithms\Rigmesh\Security\SharePolicy;
use Valgorithms\Rigmesh\Security\TrustStore;
use Valgorithms\Rigmesh\Service\IpcService;
use Valzargaming\BsmMesh\MeshApp;

final class MeshAppTest extends TestCase
{
    /** @var list<string> */
    private array $dirs = [];

    protected function tearDown(): void
    {
        foreach ($this->dirs as $dir) {
            if (!is_dir($dir)) {
                continue;
            }
            foreach (glob($dir . DIRECTORY_SEPARATOR . '*') ?: [] as $file) {
                @unlink($file);
            }
            @rmdir($dir);
        }
        $this->dirs = [];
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

    private function tempDir(): string
    {
        $dir = sys_get_temp_dir() . DIRECTORY_SEPARATOR . 'bsm-mesh-test-' . bin2hex(random_bytes(6));
        $this->dirs[] = $dir;

        return $dir;
    }

    /**
     * @param array<string, mixed> $header
     */
    private function request(int $port, array $header): Frame
    {
        $loop = Loop::get();
        $codec = new FrameCodec();
        $reply = null;
        $client = new Connector(['dns' => false], $loop);
        $client->connect('127.0.0.1:' . $port)->then(static function ($conn) use ($codec, $header, &$reply, $loop): void {
            $buffer = '';
            $conn->on('data', static function (string $chunk) use (&$buffer, $codec, &$reply, $loop): void {
                $buffer .= $chunk;
                $frames = $codec->drain($buffer);
                if ($frames !== []) {
                    $reply = $frames[0];
                    $loop->stop();
                }
            });
            $conn->write($codec->encode(new Frame($header)));
        });
        $timer = $loop->addTimer(5.0, static fn () => $loop->stop());
        $loop->run();
        $loop->cancelTimer($timer);
        self::assertInstanceOf(Frame::class, $reply, 'node did not reply');

        return $reply;
    }
}
