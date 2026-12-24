<?php

declare(strict_types=1);

namespace Valzargaming\BsmMesh;

use React\Promise\PromiseInterface;
use Valgorithms\Rigmesh\Node;
use Valgorithms\Rigmesh\Protocol\Framing\Frame;

/**
 * BYOND Server Manager's operations on a rigmesh node. The launcher (Civ13.exe, LocalMesh.cs) talks to
 * these over the node's loopback IPC. The node starts and stops no server: servers keep starting and
 * stopping through the launcher. Everything BYOND-specific lives here, so rigmesh stays game-neutral.
 */
final class MeshApp
{
    public const string VERSION = '0.1.0';
    public const string SCHEMA = 'bsm.mesh.v1';

    public function __construct(private readonly Node $node)
    {
    }

    public static function register(Node $node): self
    {
        $app = new self($node);
        $node->registerIpcOp('bsm.hello', $app->hello(...));

        return $app;
    }

    /**
     * Who this node is, for the launcher's Mesh tab. Only sanitized node status: no host names, addresses or paths.
     *
     * @return PromiseInterface<Frame>
     */
    public function hello(Frame $request): PromiseInterface
    {
        return $this->node->status()->then(static fn (array $status): Frame => new Frame([
            'ok' => true,
            'schema' => self::SCHEMA,
            'version' => self::VERSION,
            'peer_id' => (string) ($status['peer_id'] ?? ''),
            'os_env' => (string) ($status['os_env'] ?? ''),
            'php_version' => PHP_VERSION,
            'network_exposed' => (bool) ($status['network_exposed'] ?? false),
        ]));
    }
}
