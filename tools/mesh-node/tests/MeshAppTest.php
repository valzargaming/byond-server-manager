<?php

declare(strict_types=1);

namespace Valzargaming\BsmMesh\Tests;

use PHPUnit\Framework\TestCase;
use React\EventLoop\Loop;
use Valgorithms\Rigmesh\Env\EnvDoctor;
use Valgorithms\Rigmesh\Node;
use Valgorithms\Rigmesh\Protocol\Framing\Frame;
use Valgorithms\Rigmesh\Protocol\Framing\FrameCodec;
use Valgorithms\Rigmesh\Service\IpcService;
use Valzargaming\BsmMesh\MeshApp;

final class MeshAppTest extends TestCase
{
    private string $state;

    protected function setUp(): void
    {
        $this->state = sys_get_temp_dir() . DIRECTORY_SEPARATOR . 'bsm-mesh-test-' . bin2hex(random_bytes(6));
    }

    protected function tearDown(): void
    {
        foreach (['ipc.json', 'ipc-token'] as $file) {
            @unlink($this->state . DIRECTORY_SEPARATOR . $file);
        }
        @rmdir($this->state);
    }

    public function testHelloOverLoopbackIpc(): void
    {
        $loop = Loop::get();
        $node = Node::localOnly(new EnvDoctor([]), $loop);
        MeshApp::register($node);
        $info = (new IpcService($node, $this->state))->start();

        self::assertSame('127.0.0.1', $info['host']);
        $token = trim((string) file_get_contents($this->state . DIRECTORY_SEPARATOR . 'ipc-token'));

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
        self::assertFileDoesNotExist($this->state . DIRECTORY_SEPARATOR . 'ipc.json');
    }

    /**
     * One request on its own connection, driving the shared loop until the node replies.
     *
     * @param array<string, mixed> $header
     */
    private function request(int $port, array $header): Frame
    {
        $loop = Loop::get();
        $codec = new FrameCodec();
        $reply = null;
        $client = new \React\Socket\Connector([], $loop);
        $client->connect('127.0.0.1:' . $port)->then(function ($conn) use ($codec, $header, &$reply, $loop): void {
            $buffer = '';
            $conn->on('data', function (string $chunk) use (&$buffer, $codec, &$reply, $loop): void {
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
