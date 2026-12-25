using Civ13.Launcher;
using Civ13.ServerManagement.Mesh;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

// host.json "mesh", PHP choice, the node's serve command, and status/doctor/shutdown against a fake node on
// 127.0.0.1. PHP probes are injected; no PHP or rigmesh runs, and the only socket is the loopback fake.
static class LocalMeshTests {
    public static async Task<int> Run(string root) {
        var assertions = 0;
        void Require(bool condition, string message) {
            assertions++;
            if (!condition) throw new Exception("Local mesh contract: " + message);
        }
        var dir = Path.Combine(root, "local-mesh");
        var launcher = Path.Combine(dir, "launcher");
        var game = Path.Combine(dir, "game");
        var node = Path.Combine(dir, "mesh node");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(Path.Combine(node, "bin"));
        Directory.CreateDirectory(Path.Combine(node, "vendor"));
        File.WriteAllText(Path.Combine(game, "civ13.dmb"), "");
        var php = Path.Combine(dir, "php.exe");
        File.WriteAllText(php, "");
        void Write(object value) => File.WriteAllText(Path.Combine(launcher, LocalHosting.FileName), JsonSerializer.Serialize(value));
        HostProfile Load(object mesh) {
            Write(new { schema = 1, game_directory = game, world = "civ13.dmb", port = 1714, mesh });
            return LocalHosting.Load(launcher)!;
        }

        // ---- host.json ----
        Write(new { schema = 1, game_directory = game, world = "civ13.dmb", port = 1714 });
        var plain = LocalHosting.Load(launcher)!;
        Require(plain.Mesh is null && plain.MeshProblem is null && plain.Port == 1714, "a host.json without mesh is read exactly as before");
        var off = Load(new { enabled = false, root = Path.Combine(dir, "not set up yet") });
        Require(off.Mesh is { Enabled: false, Php: null } && off.MeshProblem is null, "a mesh that is off only needs an absolute root");
        var notReady = Load(new { enabled = true, root = node });
        Require(notReady.Mesh is null && notReady.MeshProblem!.Contains("composer install") && notReady.Port == 1714, "an enabled mesh without bin/bsm-mesh and vendor is a problem, and hosting still loads");
        File.WriteAllText(Path.Combine(node, "bin", "bsm-mesh"), "");
        File.WriteAllText(Path.Combine(node, "vendor", "autoload.php"), "");
        var on = Load(new { enabled = true, root = node, php });
        Require(on.Mesh is { Enabled: true } m && m.Root == Path.GetFullPath(node) && m.Php == php && on.MeshProblem is null, "enabled mesh read");
        foreach (var (bad, why) in new (object, string)[] {
                ("yes", "mesh that is not an object"),
                (new { root = node }, "mesh without enabled"),
                (new { enabled = "true", root = node }, "enabled that is not a boolean"),
                (new { enabled = true, root = "relative" }, "relative root"),
                (new { enabled = true }, "no root"),
                (new { enabled = true, root = node, php = "php" }, "relative php"),
                (new { enabled = true, root = node, php = Path.Combine(dir, "missing.exe") }, "missing php") }) {
            var loaded = Load(bad);
            Require(loaded.Mesh is null && loaded.MeshProblem is { Length: > 0 } && loaded.Port == 1714, why + " is a problem that keeps hosting");
        }

        // ---- PHP choice: mesh.php is final, otherwise bot.php ----
        var probed = new List<string>();
        (int, string) Answer(ProcessStartInfo step, string json) {
            probed.Add(step.FileName);
            Require(step.ArgumentList.SequenceEqual(MeshPhp.ProbeArgs) && LocalHosting.LimitOf(step) == LocalMesh.ProbeLimit && !step.UseShellExecute, "probe argv and limit");
            return (0, json + "\n");
        }
        var chosen = LocalMesh.ChoosePhp(on.Mesh!, null, step => Answer(step, "{\"version\":\"8.6.1\",\"sodium\":true}"));
        Require(chosen.Chosen is { Path: var p1, Source: "host.json mesh.php" } && p1 == php && probed.SequenceEqual([php]), "mesh.php chosen");
        probed.Clear();
        var oldPhp = LocalMesh.ChoosePhp(on.Mesh!, null, step => Answer(step, "{\"version\":\"8.3.0\",\"sodium\":true}"));
        Require(oldPhp.Chosen is null && oldPhp.Tried.Count == 1 && LocalMesh.DescribeNoPhp(oldPhp.Tried).Contains("older than 8.6"), "an old mesh.php is reported, not replaced");
        var botPhp = Path.Combine(dir, "bot-php.exe");
        File.WriteAllText(botPhp, "");
        var bot = new HostBot(botPhp, dir, Path.Combine(dir, "profile.json"), 25565);
        probed.Clear();
        var fromBot = LocalMesh.ChoosePhp(on.Mesh! with { Php = null }, bot, step => Answer(step, "{\"version\":\"8.6.1\",\"sodium\":true}"));
        Require(fromBot.Chosen?.Source == "host.json bot.php" && probed[0] == botPhp, "the host's bot PHP is used when mesh.php is not set");
        var broken = LocalMesh.ChoosePhp(on.Mesh!, null, _ => throw new IOException("boom"));
        Require(broken.Chosen is null && broken.Tried[0].Problem!.Contains("boom"), "a PHP that cannot run is reported");
        Require(LocalMesh.DescribeNoPhp([]).Contains("mesh.php"), "no PHP at all names mesh.php");

        // ---- serve command ----
        var state = LocalMesh.StateDir(launcher);
        Require(state == Path.Combine(launcher, "mesh"), "state folder is a new subfolder of the launcher data folder");
        var serve = LocalMesh.Serve(on.Mesh!, php, state);
        Require(serve.FileName == php && serve.WorkingDirectory == on.Mesh!.Root && !serve.UseShellExecute && serve.CreateNoWindow
            && serve.ArgumentList.SequenceEqual([Path.Combine(on.Mesh!.Root, "bin", "bsm-mesh"), "serve", "--state", state])
            && serve.RedirectStandardError && !serve.RedirectStandardOutput, "serve argv");
        var refused = false;
        try { LocalMesh.Serve(off.Mesh!, php, state); } catch (InvalidOperationException) { refused = true; }
        Require(refused, "a mesh that is off never starts");

        // ---- status, doctor and shutdown against a fake node ----
        var none = await LocalMesh.Status(state);
        Require(!none.Running && none.Summary == "Not running", "no node: not running");
        Require(!await LocalMesh.Shutdown(state), "no node: shutdown cannot be asked");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var token = new string('d', 64);
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, MeshIpcInfo.TokenFile), token);
        File.WriteAllText(Path.Combine(state, MeshIpcInfo.InfoFile), JsonSerializer.Serialize(new {
            schema = MeshIpcInfo.Schema, host = "127.0.0.1", port, pid = Environment.ProcessId, php_version = "8.6.1", started_unix = 1798000000, token_file = MeshIpcInfo.TokenFile }));
        var ops = new List<string>();
        var server = Task.Run(async () => {
            for (var i = 0; i < 3; i++) {
                using var conn = await listener.AcceptTcpClientAsync();
                var stream = conn.GetStream();
                var buffer = new MemoryStream();
                var chunk = new byte[4096];
                Rm01Frame? request = null;
                while (request == null) {
                    var n = await stream.ReadAsync(chunk);
                    if (n == 0) break;
                    buffer.Write(chunk, 0, n);
                    request = Rm01.TryDecode(buffer.ToArray(), out _);
                }
                if (request == null) continue;
                var op = request.Header["op"]!.GetValue<string>();
                lock (ops) ops.Add(op + (request.Header["token"]?.GetValue<string>() == token ? "" : " (bad token)"));
                JsonObject reply = op switch {
                    "bsm.hello" => new JsonObject { ["ok"] = true, ["schema"] = "bsm.mesh.v1", ["version"] = "0.1.0", ["peer_id"] = "abc123",
                        ["os_env"] = "windows", ["php_version"] = "8.6.1", ["network_exposed"] = false },
                    "doctor" => new JsonObject { ["ok"] = true, ["php"] = new JsonObject { ["ok"] = true } },
                    "shutdown" => new JsonObject { ["ok"] = true, ["stopping"] = true },
                    _ => new JsonObject { ["error"] = "unknown op" },
                };
                await stream.WriteAsync(Rm01.Encode(reply));
            }
        });
        var running = await LocalMesh.Status(state);
        Require(running.Running && running.Details.Contains("Peer ID: abc123") && running.Details.Contains("Network: off (local only)")
            && running.Details.Any(d => d.StartsWith($"Local port: {port} (127.0.0.1 only)")), "running node status: " + string.Join(" | ", running.Details));
        var doctor = await LocalMesh.Doctor(state);
        Require(doctor.Count == 1 && doctor[0].StartsWith("php: "), "doctor lines");
        Require(await LocalMesh.Shutdown(state), "shutdown asked");
        await server;
        listener.Stop();
        Require(ops.SequenceEqual(["bsm.hello", "doctor", "shutdown"]), "ops sent with the token: " + string.Join(", ", ops));
        // ipc.json left behind by a node that is gone reads as not answering, and the ready wait gives up when the node exits.
        var stale = await LocalMesh.Status(state);
        Require(!stale.Running && stale.Summary == "Not answering", "stale ipc.json");
        var gone = await LocalMesh.WaitReady(state, () => false, TimeSpan.FromSeconds(5));
        Require(!gone.Running && gone.Summary.Contains("stopped while starting"), "ready wait stops when the node exits");

        // ---- MeshServeCommand ----
        Require(MeshServeCommand.Parse(["--mesh-serve", "--once", "--read-only", "--root", launcher]) == (true, launcher, true), "mesh-serve parse");
        var parseRejected = false;
        try { MeshServeCommand.Parse(["--mesh-serve", "--once", "--once"]); } catch (ArgumentException) { parseRejected = true; }
        Require(parseRejected, "mesh-serve rejects repeated --once");
        var badRootRejected = false;
        try { MeshServeCommand.Parse(["--mesh-serve", "--root", "relative"]); } catch (ArgumentException) { badRootRejected = true; }
        Require(badRootRejected, "mesh-serve rejects relative --root");

        // Multi-host LocalRegions selection.
        var groupPath = Path.Combine(dir, "group.json");
        File.WriteAllText(groupPath, JsonSerializer.Serialize(new {
            group = "g", root = Path.Combine(dir, "group-root"), host_id = "box2",
            hosts = new Dictionary<string, object> { ["box1"] = new { primary = true }, ["box2"] = new { } },
            regions = new object[] {
                new { id = "mainland" },
                new { id = "ocean", host = "box2" },
                new { id = "desert", host = "box1" },
            },
        }));
        var box2Regions = MeshServeCommand.LocalRegions(groupPath)!;
        Require(box2Regions.SetEquals(["ocean"]), "box2 owns only ocean: " + string.Join(",", box2Regions));
        File.WriteAllText(groupPath, JsonSerializer.Serialize(new {
            group = "g", root = Path.Combine(dir, "group-root"),
            regions = new object[] { new { id = "mainland" }, new { id = "ocean" } },
        }));
        Require(MeshServeCommand.LocalRegions(groupPath)!.SetEquals(["mainland", "ocean"]), "single-host owns all regions");

        // Exit 2 when host.json has no control.group or mesh is disabled.
        using (var output = new StringWriter())
            Require(await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None) == 2, "mesh-serve without control.group exits 2");

        var repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "gaia-host"));
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "shard-group"));
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "windows", "host"));
        File.WriteAllText(Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), "");
        File.WriteAllText(Path.Combine(repo, "scripts", "shard-group", "shard_group.py"), "");
        File.WriteAllText(Path.Combine(repo, "scripts", "windows", "host", "deploy.bat"), "");
        File.WriteAllText(Path.Combine(repo, "scripts", "windows", "host", "restart-host.bat"), "");
        var serverConfig = Path.Combine(dir, "server.json");
        File.WriteAllText(serverConfig, "{}");
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = groupPath },
            mesh = new { enabled = false, root = node },
        });
        using (var output = new StringWriter())
            Require(await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None) == 2, "mesh-serve with mesh disabled exits 2");

        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = groupPath },
            mesh = new { enabled = true, root = node, php },
        });
        using (var output = new StringWriter())
            Require(await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None, _ => null) == 3, "mesh-serve with no node exits 3");

        // Exit 0 --once with fake loopback broker: authorized status executes; desktop-only kill is refused.
        var serveListener = new TcpListener(IPAddress.Loopback, 0);
        serveListener.Start();
        var servePort = ((IPEndPoint)serveListener.LocalEndpoint).Port;
        var serveToken = new string('f', 64);
        var queued = new Queue<JsonObject>(new[] {
            new JsonObject {
                ["request_id"] = "s-1", ["script"] = "shard_group", ["region"] = "ocean",
                ["args"] = new JsonArray("status", "--region", "ocean"), ["scopes"] = new JsonArray("observe"),
            },
            new JsonObject {
                ["request_id"] = "s-2", ["script"] = "shard_group", ["region"] = "ocean",
                ["args"] = new JsonArray("kill", "--region", "ocean"),
                ["scopes"] = new JsonArray("observe", "lifecycle", "control"), ["confirmed"] = true, ["receipt_id"] = "rcpt_12345678",
            },
        });
        var serveReplies = new List<JsonObject>();
        var serveTask = Task.Run(async () => {
            for (var i = 0; i < 4; i++) {
                using var conn = await serveListener.AcceptTcpClientAsync();
                var stream = conn.GetStream();
                var buffer = new MemoryStream();
                var chunk = new byte[4096];
                Rm01Frame? req = null;
                while (req == null) {
                    var n = await stream.ReadAsync(chunk);
                    if (n == 0) break;
                    buffer.Write(chunk, 0, n);
                    req = Rm01.TryDecode(buffer.ToArray(), out _);
                }
                if (req == null) continue;
                var op = req.Header["op"]!.GetValue<string>();
                if (op == "bsm.next") {
                    await stream.WriteAsync(Rm01.Encode(new JsonObject { ["ok"] = true, ["request"] = queued.Dequeue() }));
                } else if (op == "bsm.reply") {
                    lock (serveReplies) serveReplies.Add(req.Header);
                    await stream.WriteAsync(Rm01.Encode(new JsonObject { ["ok"] = true }));
                }
            }
        });
        var ran = 0;
        var fakeRunner = new ServeFakeRunner(() => { ran++; return "{\"ok\":true,\"state\":\"awake\"}"; });
        using (var output = new StringWriter()) {
            var code = await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None,
                _ => new MeshClient(servePort, serveToken, TimeSpan.FromSeconds(5)), _ => fakeRunner, TimeSpan.FromMilliseconds(200));
            Require(code == 0 && output.ToString().Contains("handled s-1"), "mesh-serve handled authorized op: " + output);
        }
        using (var output = new StringWriter()) {
            var code = await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None,
                _ => new MeshClient(servePort, serveToken, TimeSpan.FromSeconds(5)), _ => fakeRunner, TimeSpan.FromMilliseconds(200));
            Require(code == 0 && output.ToString().Contains("refused s-2"), "mesh-serve refused desktop-only op: " + output);
        }
        await serveTask;
        serveListener.Stop();
        Require(ran == 1 && serveReplies.Count == 2 && serveReplies[0]["ok"]!.GetValue<bool>() && !serveReplies[1]["ok"]!.GetValue<bool>(),
            "mesh-serve executed only authorized action and replied to both");

        // Invalid topology fails closed with exit 2 without connecting to node.
        var badGroupPath = Path.Combine(dir, "bad-group.json");
        File.WriteAllText(badGroupPath, JsonSerializer.Serialize(new {
            group = "g", root = Path.Combine(dir, "group-root"), host_id = "box1",
            hosts = new Dictionary<string, object> {
                ["box1"] = new { primary = true },
                ["box2"] = new { peer_id = "bad peer" },
            },
            regions = new object[] { new { id = "mainland" }, new { id = "ocean", host = "box2" } },
        }));
        Require(!MeshServeCommand.TryLocalRegions(badGroupPath, out var badRegions, out var badErr) && badRegions == null && badErr != null,
            "TryLocalRegions fails on invalid peer_id");
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = badGroupPath },
            mesh = new { enabled = true, root = node, php },
        });
        var connectedOnBad = false;
        using (var output = new StringWriter()) {
            var code = await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None,
                _ => { connectedOnBad = true; return null; });
            Require(code == 2 && !connectedOnBad && output.ToString().Contains("local region ownership"),
                "mesh-serve rejects invalid topology before connecting: " + output);
        }

        // Valid coordinator-only host (0 owned regions) returns empty non-null set, starts cleanly, and refuses remote region.
        var emptyOwnerPath = Path.Combine(dir, "box3-group.json");
        File.WriteAllText(emptyOwnerPath, JsonSerializer.Serialize(new {
            group = "g", root = Path.Combine(dir, "group-root"), host_id = "box3",
            hosts = new Dictionary<string, object> {
                ["box1"] = new { primary = true },
                ["box2"] = new { },
                ["box3"] = new { },
            },
            regions = new object[] { new { id = "mainland" }, new { id = "ocean", host = "box2" } },
        }));
        Require(MeshServeCommand.TryLocalRegions(emptyOwnerPath, out var box3Regions, out var box3Err)
            && box3Regions != null && box3Regions.Count == 0 && box3Err == null,
            "coordinator-only host yields valid empty non-null ownership set");
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = emptyOwnerPath },
            mesh = new { enabled = true, root = node, php },
        });
        var box3Replies = new List<JsonObject>();
        var box3Queue = new Queue<JsonObject>(new[] {
            new JsonObject {
                ["request_id"] = "b3-1", ["script"] = "shard_group", ["region"] = "ocean",
                ["args"] = new JsonArray("status", "--region", "ocean"), ["scopes"] = new JsonArray("observe"),
            },
        });
        var box3Fake = new InlineMeshClient((op, fields) => {
            if (op == "bsm.next") return new MeshReply(true, null, new JsonObject { ["ok"] = true, ["request"] = box3Queue.Dequeue() }, []);
            if (op == "bsm.reply") { box3Replies.Add((JsonObject)fields!.DeepClone()); return new MeshReply(true, null, new JsonObject { ["ok"] = true }, []); }
            return new MeshReply(false, "unexpected", new JsonObject(), []);
        });
        using (var output = new StringWriter()) {
            var code = await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None,
                _ => box3Fake, _ => fakeRunner, TimeSpan.FromMilliseconds(200));
            Require(code == 0 && output.ToString().Contains("refused b3-1") && box3Replies.Count == 1 && !box3Replies[0]["ok"]!.GetValue<bool>(),
                "coordinator-only mesh-serve refuses remote ocean: " + output);
        }

        // --once returns 1 on bsm.next error and 0 on idle.
        using (var output = new StringWriter()) {
            var errCode = await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None,
                _ => new InlineMeshClient((_, _) => new MeshReply(false, "poll boom", new JsonObject(), [])),
                _ => fakeRunner, TimeSpan.FromMilliseconds(200));
            Require(errCode == 1 && output.ToString().Contains("poll boom"), "mesh-serve --once exits 1 on bsm.next error: " + output);
        }
        using (var output = new StringWriter()) {
            var idleCode = await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", launcher], output, CancellationToken.None,
                _ => new InlineMeshClient((_, _) => new MeshReply(true, null, new JsonObject { ["ok"] = true, ["empty"] = true }, [])),
                _ => fakeRunner, TimeSpan.FromMilliseconds(200));
            Require(idleCode == 0 && output.ToString().Contains("idle"), "mesh-serve --once exits 0 on idle: " + output);
        }

        // Restore groupPath host.json for subsequent tests.
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = groupPath },
            mesh = new { enabled = true, root = node, php },
        });

        // ---- Embedded PHP pin & EnsurePhp fallback (D3 / B1b) ----
        var embeddedPin = Civ13.Launcher.Program.RequiredMeshPhp();
        Require(embeddedPin is { Schema: 1, Version: "8.6.1", Platform: "win-x64" }
            && embeddedPin.Url.StartsWith("https://downloads.php.net/~windows/releases/", StringComparison.Ordinal),
            "embedded php.json validated");
        byte[] BuildPortableZip() {
            using var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true)) {
                foreach (var (name, content) in new[] { ("php.exe", "fake-php"), ("ext/php_sodium.dll", "fake-sodium") }) {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open(), System.Text.Encoding.ASCII);
                    writer.Write(content);
                }
            }
            return ms.ToArray();
        }
        var portableZip = BuildPortableZip();
        var portableSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(portableZip)).ToLowerInvariant();
        var testPin = embeddedPin with { Sha256 = portableSha };
        var dlCount = 0;
        Task FakePortableDownload(string _, string dest, CancellationToken __) { dlCount++; return File.WriteAllBytesAsync(dest, portableZip); }

        // Host bot.php 8.6+ wins without downloading.
        var ensureHost = await LocalMesh.EnsurePhp(on.Mesh! with { Php = null }, bot, Path.Combine(dir, "ens-host"), testPin,
            run: step => Answer(step, "{\"version\":\"8.6.1\",\"sodium\":true}"), download: FakePortableDownload, isWindows: true);
        Require(ensureHost is { Chosen.Source: "host.json bot.php", Downloaded: false } && dlCount == 0, "host PHP avoids download");

        // Explicit mesh.php is final: never downloads even when unsuitable.
        var ensureExplicit = await LocalMesh.EnsurePhp(on.Mesh!, null, Path.Combine(dir, "ens-explicit"), testPin,
            run: step => Answer(step, "{\"version\":\"8.3.0\",\"sodium\":true}"), download: FakePortableDownload, isWindows: true);
        Require(ensureExplicit is { Chosen: null, Downloaded: false } && dlCount == 0, "explicit mesh.php never triggers download");

        // Non-Windows never downloads the Windows PHP zip.
        var ensureLinux = await LocalMesh.EnsurePhp(on.Mesh! with { Php = null }, bot, Path.Combine(dir, "ens-linux"), testPin,
            run: step => Answer(step, "{\"version\":\"8.3.0\",\"sodium\":true}"), download: FakePortableDownload, isWindows: false);
        Require(ensureLinux is { Chosen: null, Downloaded: false } && dlCount == 0, "non-Windows never downloads Windows PHP zip");

        // Windows with old host PHP downloads pinned portable PHP, verifies receipt + php.ini, then reuses cache.
        var ensureState = Path.Combine(dir, "ens-win");
        var ensureExe = MeshPhpInstaller.ExecutablePath(ensureState, testPin);
        var ensureWin = await LocalMesh.EnsurePhp(on.Mesh! with { Php = null }, bot, ensureState, testPin,
            run: step => step.FileName == ensureExe ? (0, "{\"version\":\"8.6.1\",\"sodium\":true}\n") : (0, "{\"version\":\"8.3.0\",\"sodium\":true}\n"),
            download: FakePortableDownload, isWindows: true);
        Require(ensureWin is { Chosen.Suitable: true, Chosen.Source: "portable PHP 8.6.1", Downloaded: true } && dlCount == 1
            && File.ReadAllText(Path.Combine(Path.GetDirectoryName(ensureWin.Chosen!.Path)!, "php.ini")).Contains("extension=sodium"),
            $"Windows fallback downloads and probes portable PHP (got {ensureWin.Chosen?.Source}, downloaded={ensureWin.Downloaded}, dl={dlCount})");
        var ensureCached = await LocalMesh.EnsurePhp(on.Mesh! with { Php = null }, bot, ensureState, testPin,
            run: step => step.FileName == ensureExe ? (0, "{\"version\":\"8.6.1\",\"sodium\":true}\n") : (0, "{\"version\":\"8.3.0\",\"sodium\":true}\n"),
            download: FakePortableDownload, isWindows: true);
        Require(ensureCached is { Chosen.Suitable: true, Chosen.Source: "portable PHP 8.6.1", Downloaded: false } && dlCount == 1,
            "second EnsurePhp reuses cached portable PHP without downloading");

        // If downloaded PHP fails probe (e.g. missing VC++ runtime / sodium), return null with failure in Tried.
        var failState = Path.Combine(dir, "ens-fail");
        var failExe = MeshPhpInstaller.ExecutablePath(failState, testPin);
        var ensureFail = await LocalMesh.EnsurePhp(on.Mesh! with { Php = null }, bot, failState, testPin,
            run: step => step.FileName == failExe ? (0, "{\"version\":\"8.6.1\",\"sodium\":false}\n") : (0, "{\"version\":\"8.3.0\",\"sodium\":true}\n"),
            download: FakePortableDownload, isWindows: true);
        Require(ensureFail is { Chosen: null, Downloaded: true } && ensureFail.Tried.Last().Problem!.Contains("sodium"),
            "unsuitable downloaded PHP reported cleanly");

        // ---- MeshCommand (--mesh CLI) ----
        var cliPubKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        Require(MeshCommand.Parse(["--mesh", "status", "--root", launcher]) is { Action: "status", Root: var mr } && mr == launcher, "mesh status parse");
        Require(MeshCommand.Parse(["--mesh", "pair-begin"]).Scopes.SequenceEqual([MeshScopes.Observe]), "pair-begin defaults to least-privilege observe");
        Require(MeshCommand.Parse(["--mesh", "pair-begin", "--scopes", "observe,control", "--ttl", "120"]) is { Scopes: ["observe", "control"], TtlSeconds: 120 }, "pair-begin scopes and ttl");
        Require(MeshCommand.Parse(["--mesh", "pair-accept", "tok-1", "--address", "10.0.0.2:7777", "--scopes", "observe", "--public-key", cliPubKey]) is { Target: "tok-1", Address: "10.0.0.2:7777", PublicKeyB64: var pk } && pk == cliPubKey, "pair-accept parse");
        Require(MeshCommand.Parse(["--mesh", "revoke", "peer-box2"]).Target == "peer-box2", "revoke parse");
        Require(MeshCommand.Parse(["--mesh", "estop", "--reason", "test"]).Reason == "test", "estop parse");
        Require(MeshCommand.Parse(["--mesh", "tunnels", "--sync"]).Sync, "tunnels --sync parse");
        Require(MeshCommand.Parse(["--mesh", "placement", "--root", launcher]).Action == "placement", "placement parse");
        Require(MeshCommand.Parse(["--mesh", "move-plan", "ocean", "--to", "box2", "--root", launcher]) is { Action: "move-plan", Target: "ocean", ToHost: "box2" }, "move-plan parse");
        foreach (var badArgs in new[] {
            new[] { "--mesh" },
            new[] { "--mesh", "bogus" },
            new[] { "--mesh", "pair-accept" },
            new[] { "--mesh", "pair-accept", "tok-1" },
            new[] { "--mesh", "pair-accept", "tok-1", "--public-key", "not-base64!" },
            new[] { "--mesh", "pair-accept", "tok-1", "--public-key", Convert.ToBase64String([1, 2, 3]) },
            new[] { "--mesh", "status", "--public-key", cliPubKey },
            new[] { "--mesh", "revoke", "../bad" },
            new[] { "--mesh", "pair-begin", "--scopes", "admin" },
            new[] { "--mesh", "status", "--sync" },
            new[] { "--mesh", "placement", "--to", "box2" },
            new[] { "--mesh", "move-plan" },
            new[] { "--mesh", "move-plan", "ocean" },
            new[] { "--mesh", "move-plan", "bad/region", "--to", "box2" },
            new[] { "--mesh", "move-plan", "ocean", "--to", "bad host" },
        }) {
            var bad = false;
            try { MeshCommand.Parse(badArgs); } catch (ArgumentException) { bad = true; }
            Require(bad, "mesh parse rejected: " + string.Join(" ", badArgs));
        }

        // Offline planned tunnels (no node needed).
        var singleGroup = Path.Combine(dir, "single-group.json");
        File.WriteAllText(singleGroup, JsonSerializer.Serialize(new {
            group = "g", root = Path.Combine(dir, "single-root"),
            regions = new[] { new { id = "mainland", port = 1714 } },
        }));
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = singleGroup },
            mesh = new { enabled = true, root = node, php },
        });
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "tunnels", "--root", launcher], output, CancellationToken.None) == 0
                && output.ToString().Contains("No remote tunnels needed"), "single-host tunnels output: " + output);
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "placement", "--root", launcher], output, CancellationToken.None) == 0
                && output.ToString().Contains("Single-host group"), "single-host placement output: " + output);
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "move-plan", "mainland", "--to", "box2", "--root", launcher], output, CancellationToken.None) == 1
                && output.ToString().Contains("Move plan refused:"), "single-host move-plan refused: " + output);

        var multiGroup = Path.Combine(dir, "multi-group.json");
        File.WriteAllText(multiGroup, JsonSerializer.Serialize(new {
            group = "g", root = Path.Combine(dir, "multi-root"), host_id = "box1",
            hosts = new Dictionary<string, object> {
                ["box1"] = new { primary = true },
                ["box2"] = new { peer_id = "peer-box2", doorman_port = 1701 },
            },
            regions = new object[] {
                new { id = "mainland", port = 1714, transfer_port = 1814 },
                new { id = "ocean", host = "box2", port = 1720, transfer_port = 1820 },
            },
        }));
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = multiGroup },
            mesh = new { enabled = true, root = node, php },
        });
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "tunnels", "--root", launcher], output, CancellationToken.None) == 0
                && output.ToString().Contains("Planned loopback tunnels (3):") && output.ToString().Contains("127.0.0.1:1720"),
                "multi-host planned tunnels output: " + output);
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "placement", "--root", launcher], output, CancellationToken.None) == 0
                && output.ToString().Contains("Placement proposals (advisory):"), "multi-host placement output: " + output);
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "move-plan", "mainland", "--to", "box2", "--root", launcher], output, CancellationToken.None) == 0
                && output.ToString().Contains("Move plan for mainland: box1 -> box2")
                && output.ToString().Contains("Operator approval required; no changes were made."),
                "multi-host move-plan output: " + output);
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "move-plan", "ocean", "--to", "box2", "--root", launcher], output, CancellationToken.None) == 1
                && output.ToString().Contains("already hosted"), "multi-host same-host move-plan refused: " + output);

        var badGroup = Path.Combine(dir, "bad-group.json");
        File.WriteAllText(badGroup, "{not valid json");
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = badGroup },
            mesh = new { enabled = true, root = node, php },
        });
        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "placement", "--root", launcher], output, CancellationToken.None) == 2
                && output.ToString().Contains("could not read group config"), "malformed group placement exits 2: " + output);
        Write(new {
            schema = 1, game_directory = game, world = "civ13.dmb", port = 1714,
            control = new { python = php, script = Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), config = serverConfig, group = multiGroup },
            mesh = new { enabled = true, root = node, php },
        });

        using (var output = new StringWriter())
            Require(await MeshCommand.Run(["--mesh", "status", "--root", launcher], output, CancellationToken.None, _ => null) == 3,
                "mesh status exits 3 when no node runs");

        // Live fake loopback RM01 broker exercising status, peers, pair-begin, pair-accept, revoke, estop, tunnels --sync.
        var cliListener = new TcpListener(IPAddress.Loopback, 0);
        cliListener.Start();
        var cliPort = ((IPEndPoint)cliListener.LocalEndpoint).Port;
        var cliToken = new string('9', 64);
        var cliOps = new List<string>();
        var cliTask = Task.Run(async () => {
            for (var i = 0; i < 7; i++) {
                using var conn = await cliListener.AcceptTcpClientAsync();
                var stream = conn.GetStream();
                var buf = new MemoryStream();
                var chunk = new byte[4096];
                Rm01Frame? req = null;
                while (req == null) {
                    var n = await stream.ReadAsync(chunk);
                    if (n == 0) break;
                    buf.Write(chunk, 0, n);
                    req = Rm01.TryDecode(buf.ToArray(), out _);
                }
                if (req == null) continue;
                var op = req.Header["op"]!.GetValue<string>();
                lock (cliOps) cliOps.Add(op);
                if (op == "bsm.pair.accept") {
                    if (req.Header["token"]?.GetValue<string>() != cliToken || req.Header["pairing_token"]?.GetValue<string>() != "tok-xyz"
                            || req.Header["public_key_b64"]?.GetValue<string>() != cliPubKey)
                        throw new Exception("bsm.pair.accept did not preserve IPC token, pairing_token, and public_key_b64");
                }
                JsonObject reply = op switch {
                    "bsm.hello" => new JsonObject { ["ok"] = true, ["version"] = "0.1.0" },
                    "bsm.peers" => new JsonObject { ["ok"] = true, ["peers"] = new JsonArray(new JsonObject { ["peer_id"] = "peer-box2", ["connected"] = true, ["scopes"] = new JsonArray("observe") }) },
                    "bsm.pair.begin" => new JsonObject { ["ok"] = true, ["token"] = "tok-xyz", ["scopes"] = new JsonArray("observe") },
                    "bsm.pair.accept" => new JsonObject { ["ok"] = true },
                    "bsm.revoke" => new JsonObject { ["ok"] = true },
                    "bsm.estop" => new JsonObject { ["ok"] = true },
                    "bsm.tunnels" => new JsonObject { ["ok"] = true, ["tunnels"] = new JsonArray(new JsonObject { ["purpose"] = "game", ["region"] = "ocean", ["peer_id"] = "peer-box2", ["local_port"] = 1720, ["remote_port"] = 1720, ["active"] = true }) },
                    _ => new JsonObject { ["error"] = "unexpected" },
                };
                await stream.WriteAsync(Rm01.Encode(reply));
            }
        });
        Func<string, IMeshClient?> connectCli = _ => new MeshClient(cliPort, cliToken, TimeSpan.FromSeconds(5));
        foreach (var (cmd, expect) in new[] {
            (new[] { "--mesh", "status", "--root", launcher }, "Mesh node running."),
            (new[] { "--mesh", "peers", "--root", launcher }, "peer-box2 (connected)"),
            (new[] { "--mesh", "pair-begin", "--root", launcher }, "tok-xyz"),
            (new[] { "--mesh", "pair-accept", "tok-xyz", "--address", "10.0.0.2:7777", "--public-key", cliPubKey, "--root", launcher }, "Pairing accepted"),
            (new[] { "--mesh", "revoke", "peer-box2", "--root", launcher }, "Revoked peer peer-box2"),
            (new[] { "--mesh", "estop", "--reason", "drill", "--root", launcher }, "emergency stop activated"),
            (new[] { "--mesh", "tunnels", "--sync", "--root", launcher }, "Synced 3 tunnel(s)."),
        }) {
            using var output = new StringWriter();
            var rc = await MeshCommand.Run(cmd, output, CancellationToken.None, connectCli);
            Require(rc == 0 && output.ToString().Contains(expect), $"mesh {cmd[1]} output: {output}");
        }
        await cliTask;
        cliListener.Stop();
        Require(cliOps.SequenceEqual(["bsm.hello", "bsm.peers", "bsm.pair.begin", "bsm.pair.accept", "bsm.revoke", "bsm.estop", "bsm.tunnels"]),
            "mesh CLI sent all ops over loopback: " + string.Join(",", cliOps));

        // MeshServeCommand returns exit 2 on malformed host.json instead of throwing.
        var badHostDir = Path.Combine(dir, "bad-host-json");
        Directory.CreateDirectory(badHostDir);
        File.WriteAllText(Path.Combine(badHostDir, LocalHosting.FileName), "{not valid json");
        using (var output = new StringWriter()) {
            var badHostCode = await MeshServeCommand.Run(["--mesh-serve", "--once", "--root", badHostDir], output, CancellationToken.None);
            Require(badHostCode == 2 && output.ToString().Contains("could not read host.json"), "mesh-serve exits 2 on malformed host.json: " + output);
        }

        // Mesh tab helpers: PlanTunnels, FormatPeers, FormatPlacementPreview, ControlClient.
        var singleControl = new HostControl(php, Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), serverConfig,
            new HostGroup(singleGroup, Path.Combine(repo, "scripts", "shard-group", "shard_group.py"), Path.Combine(dir, "deploy.bat"), Path.Combine(dir, "restart-host.bat")));
        var multiControl = new HostControl(php, Path.Combine(repo, "scripts", "gaia-host", "gaia_host.py"), serverConfig,
            new HostGroup(multiGroup, Path.Combine(repo, "scripts", "shard-group", "shard_group.py"), Path.Combine(dir, "deploy.bat"), Path.Combine(dir, "restart-host.bat")));
        var noTunnels = LocalMesh.PlanTunnels(singleControl);
        Require(noTunnels.Specs.Count == 0 && noTunnels.Header.Contains("No remote tunnels"), "single-host PlanTunnels");
        var planned = LocalMesh.PlanTunnels(multiControl);
        Require(planned.Specs.Count == 3 && planned.Lines.Any(l => l.Contains("127.0.0.1:1720 -> 1720")), "multi-host PlanTunnels");
        Require(LocalMesh.FormatPeers([]).SequenceEqual(["No paired peers."]), "FormatPeers empty");
        Require(LocalMesh.FormatPeers([new MeshPeerSummary("peer-box2", "Box 2", true, ["observe"], 1)])[0].Contains("peer-box2 (connected) scopes=observe label=Box 2"),
            "FormatPeers populated");
        Require(LocalMesh.FormatPlacementPreview(singleControl)[0].Contains("Single-host group"), "single-host placement preview");
        var offlinePreview = LocalMesh.FormatPlacementPreview(multiControl);
        Require(offlinePreview.Count == 2 && offlinePreview.All(l => l.Contains("unknown") && l.Contains("operator approval required")),
            "multi-host offline placement preview stays unknown");
        var liveMetrics = new MeshHostMetrics[] {
            new("box1", Online: true, IsPrimary: true, HasRelay: true, FreeCores: 1.5, FreeMemoryMb: 1024, FreeDiskMb: 4096, UsedPorts: new HashSet<int> { 1714 }),
            new("box2", Online: true, IsPrimary: false, HasRelay: false, FreeCores: 8.0, FreeMemoryMb: 8192, FreeDiskMb: 51200, UsedPorts: new HashSet<int> { 1720 }),
        };
        var livePlayers = new Dictionary<string, int> { ["mainland"] = 0, ["ocean"] = 0 };
        var livePreview = LocalMesh.FormatPlacementPreview(multiControl, liveMetrics, DateTimeOffset.UtcNow, livePlayers);
        Require(livePreview.Any(l => l.StartsWith("mainland: benefits (box1 -> box2)") && l.Contains("operator approval required")),
            "multi-host live placement preview proposes move with operator approval: " + string.Join(" | ", livePreview));
        var offlineFetched = await LocalMesh.FetchHostMetricsAsync(multiControl, client: null);
        Require(offlineFetched.Count == 2 && offlineFetched.All(h => !h.Online && h.FreeCores == null),
            "FetchHostMetricsAsync with null client returns offline stubs");
        var fetchedClient = new MeshControlClient(new InlineMeshClient((op, fields) => {
            Require(op == "bsm.metrics", "FetchHostMetricsAsync queries bsm.metrics");
            var peer = fields?["peer"]?.GetValue<string>();
            if (peer == null) {
                return new MeshReply(true, null, new JsonObject {
                    ["ok"] = true, ["host_id"] = "", ["peer_id"] = "peer-box1", ["online"] = true,
                    ["is_primary"] = false, ["has_relay"] = false,
                    ["free_cores"] = 1.5, ["free_memory_mb"] = 1024, ["free_disk_mb"] = 4096,
                    ["used_ports"] = new JsonArray(1714),
                }, []);
            }
            return new MeshReply(true, null, new JsonObject {
                ["ok"] = true, ["host_id"] = "spoofed-id", ["peer_id"] = peer, ["online"] = true,
                ["is_primary"] = true, ["has_relay"] = true,
                ["free_cores"] = 8.0, ["free_memory_mb"] = 8192, ["free_disk_mb"] = 51200,
                ["used_ports"] = new JsonArray(1720),
            }, []);
        }));
        var fetched = await LocalMesh.FetchHostMetricsAsync(multiControl, fetchedClient);
        var fetchedBox1 = fetched.Single(h => h.HostId == "box1");
        var fetchedBox2 = fetched.Single(h => h.HostId == "box2");
        Require(fetchedBox1 is { Online: true, IsPrimary: true, HasRelay: true, FreeCores: 1.5 }
            && fetchedBox2 is { Online: true, IsPrimary: false, HasRelay: false, FreeCores: 8.0 },
            "FetchHostMetricsAsync uses topology host ids and relay/primary roles");
        var fetchedPreview = LocalMesh.FormatPlacementPreview(multiControl, fetched, DateTimeOffset.UtcNow, livePlayers);
        Require(fetchedPreview.Any(l => l.StartsWith("mainland: benefits (box1 -> box2)") && l.Contains("operator approval required")),
            "FetchHostMetricsAsync feeds FormatPlacementPreview: " + string.Join(" | ", fetchedPreview));
        var failingClient = new MeshControlClient(new InlineMeshClient((_, _) => throw new IOException("node offline")));
        var fallbackAfterError = await LocalMesh.FetchHostMetricsAsync(multiControl, failingClient);
        Require(fallbackAfterError.Count == 2 && fallbackAfterError.All(h => !h.Online && h.FreeCores == null),
            "FetchHostMetricsAsync catches IO errors and falls back to offline stubs");
        var missingClient = LocalMesh.ControlClient(Path.Combine(dir, "missing-ipc"));
        Require(missingClient.Client == null && missingClient.Problem != null, "ControlClient missing ipc.json");

        // ---- MeshWanPanelBridge ----
        var bridgeOps = new List<(string Op, JsonObject? Fields)>();
        var bridgeClient = new MeshControlClient(new InlineMeshClient((op, fields) => {
            bridgeOps.Add((op, fields));
            return op switch {
                "bsm.panel.snapshot" => new MeshReply(true, null, new JsonObject {
                    ["ok"] = true,
                    ["schema"] = "bsm.panel.v1",
                    ["host_id"] = "box1",
                    ["peer_id"] = "peer-box1",
                    ["wan_ready"] = true,
                    ["tunnels_active"] = 2,
                    ["provenance"] = "measured",
                    ["regions"] = new JsonArray(new JsonObject {
                        ["id"] = "ocean", ["name"] = "Ocean", ["run"] = "running",
                        ["players"] = 3, ["mainland"] = false, ["problems_count"] = 0,
                    }),
                    ["host_metrics"] = new JsonObject {
                        ["host_id"] = "box1", ["peer_id"] = "peer-box1", ["online"] = true,
                        ["free_cores"] = 4, ["free_memory_mb"] = 4096, ["free_disk_mb"] = 20000,
                        ["used_ports"] = new JsonArray(1720),
                    },
                }, []),
                "bsm.panel.action" => new MeshReply(true, null, new JsonObject {
                    ["ok"] = true, ["action"] = fields?["action"]?.GetValue<string>(),
                    ["region_id"] = fields?["region_id"]?.GetValue<string>(),
                    ["queued"] = true, ["request_id"] = "pnl-1234",
                }, []),
                "bsm.pair.begin" => new MeshReply(true, null, new JsonObject {
                    ["ok"] = true, ["pairing_token"] = "wan-tok-1234",
                    ["expires_unix"] = 1798000300L, ["scopes"] = new JsonArray("observe", "lifecycle"),
                }, []),
                _ => new MeshReply(false, "unexpected op", new JsonObject(), []),
            };
        }));
        var bridge = new MeshWanPanelBridge(bridgeClient);
        Require(!MeshWanPanelBridge.RequiresCustomCa, "MeshWanPanelBridge requires no custom CA cert");
        Require(MeshWanPanelBridge.FormatSummary(true) == "WAN operator panel: ready (no custom CA required)", "WAN panel ready summary");
        Require(MeshWanPanelBridge.FormatSummary(false) == "WAN operator panel: offline (no custom CA required)", "WAN panel offline summary");

        var cards = new[] {
            new RegionCard("ocean", "Ocean", false, RegionRun.Running, "Running", 3, RegionBuild.Current, "Current", null, "", null),
            new RegionCard("../bad", "Bad", false, RegionRun.Stopped, "Stopped", 0, RegionBuild.Current, "Current", null, "", null),
        };
        var projected = MeshWanPanelBridge.ProjectRegions(cards);
        Require(projected.Count == 1 && projected[0] is { Id: "ocean", Run: "running", Players: 3 }, "ProjectRegions filters invalid ids");
        var published = await bridge.PublishSnapshotAsync(cards);
        Require(published.Ok && published.Value is { WanReady: true, TunnelsActive: 2 } && bridgeOps[^1].Fields?["regions"] is JsonArray, "PublishSnapshotAsync sends regions");
        var bridgeStatus = await bridge.ReadStatusAsync();
        Require(bridgeStatus is { Ready: true, TunnelsActive: 2, RegionCount: 1, RequiresCustomCa: false }
            && bridgeStatus.Summary == "WAN operator panel: ready (no custom CA required)", "ReadStatusAsync returns ready status");
        var actionRes = await bridge.InvokeActionAsync("ocean", "restart");
        Require(actionRes.Ok && actionRes.Value is { Action: "restart", RegionId: "ocean", Queued: true, RequestId: "pnl-1234" }, "InvokeActionAsync queues allowlisted action");
        var badActionThrew = false;
        try { await bridge.InvokeActionAsync("ocean", "kill"); } catch (ArgumentException) { badActionThrew = true; }
        Require(badActionThrew, "InvokeActionAsync rejects non-allowlisted kill");
        var invite = await bridge.CreatePairingInviteAsync();
        Require(invite.Ok && invite.Value is { Token: "wan-tok-1234" }
            && invite.Value.Scopes.SequenceEqual([MeshScopes.Observe, MeshScopes.Lifecycle]), "CreatePairingInviteAsync uses observe+lifecycle defaults");
        var offlineBridge = new MeshWanPanelBridge(new MeshControlClient(new InlineMeshClient((_, _) => throw new IOException("node down"))));
        var offlineStatus = await offlineBridge.ReadStatusAsync();
        Require(offlineStatus is { Ready: false, TunnelsActive: 0, RequiresCustomCa: false }
            && offlineStatus.Summary == "WAN operator panel: offline (no custom CA required)", "ReadStatusAsync falls back offline on IO error");

        // ---- Sidecar delegation hooks: LocalTranslator, ViewRenderer, RenderService ----
        Require(await LocalTranslator.TryTranslateViaMeshAsync("hello", "en", "es", meshTranslator: null) == null,
            "null meshTranslator returns null for local fallback");
        var meshTxClient = new MeshControlClient(new InlineMeshClient((op, fields) => {
            var targetOp = fields?["target_op"]?.GetValue<string>();
            if (op == "bsm.delegate" && targetOp == "ai.translate")
                return new MeshReply(true, null, new JsonObject { ["ok"] = true, ["text"] = "hola" }, []);
            return new MeshReply(false, "no capable peer", new JsonObject { ["ok"] = false, ["no_capable_peer"] = true }, []);
        }));
        var txDelegate = LocalTranslator.CreateMeshTranslator(meshTxClient);
        Require(await LocalTranslator.TryTranslateViaMeshAsync("hello", "en", "es", txDelegate) == "hola",
            "TryTranslateViaMeshAsync returns delegated translation");
        Require(await LocalTranslator.TryTranslateViaMeshAsync("hello", "en", "es", (_, _, _, _) => throw new IOException("down")) == null,
            "TryTranslateViaMeshAsync falls back on error");
        Require(await LocalTranslator.TryTranslateViaMeshAsync("hello", "en", "es", async (_, _, _, _) => {
            await Task.Delay(500);
            return "too-late";
        }, timeout: TimeSpan.FromMilliseconds(50)) == null,
            "TryTranslateViaMeshAsync falls back on timeout");

        byte[] goodPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 4, 5, 6];
        byte[] localPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 8, 9];
        var validDump = System.Text.Encoding.UTF8.GetBytes("""{"region":[1,1,1,1,2],"icon_size":32,"appearances":[],"icons":[],"cells":[]}""");
        var renderToolsLauncher = Path.Combine(dir, "render-tools");
        var devtoolsDir = Path.Combine(renderToolsLauncher, Civ13.Launcher.ViewRender.ViewRenderer.DevtoolsFolder, "c0ffee");
        Directory.CreateDirectory(Path.Combine(devtoolsDir, "src"));
        File.WriteAllText(Path.Combine(devtoolsDir, "package.json"), "{}");
        File.WriteAllText(Path.Combine(devtoolsDir, "src", "cli.js"), "console.log(1)");
        var devtoolsHash = Civ13.Launcher.ViewRender.ViewRenderer.TreeHash(devtoolsDir);
        var localNodeCalls = 0;
        Task<(int, string)> LocalDraw(string _, IReadOnlyList<string> args, string __, TimeSpan ___, CancellationToken ____) {
            localNodeCalls++;
            File.WriteAllBytes(args[args.ToList().IndexOf("--out") + 1], localPng);
            return Task.FromResult((0, ""));
        }
        var remoteRenderClient = new MeshControlClient(new InlinePayloadMeshClient((op, fields, payload) => {
            Require(op == "bsm.delegate" && fields?["target_op"]?.GetValue<string>() == "render.view"
                && payload != null && payload.SequenceEqual(validDump), "CreateMeshRenderDelegate sends dump bytes over render.view");
            return new MeshReply(true, null, new JsonObject { ["ok"] = true }, goodPng);
        }));
        var meshRenderer = new Civ13.Launcher.ViewRender.ViewRenderer(
            renderToolsLauncher, game, () => "/fake/node", (_, _) => throw new IOException("no dl"),
            LocalDraw, "c0ffee", devtoolsHash,
            meshRender: Civ13.Launcher.ViewRender.ViewRenderer.CreateMeshRenderDelegate(remoteRenderClient));
        var remoteRes = await meshRenderer.Render(validDump, CancellationToken.None);
        Require(remoteRes.Status == 200 && remoteRes.Png!.SequenceEqual(goodPng) && localNodeCalls == 0,
            "ViewRenderer uses valid remote PNG without calling local node");

        var badMagicRenderer = new Civ13.Launcher.ViewRender.ViewRenderer(
            renderToolsLauncher, game, () => "/fake/node", (_, _) => throw new IOException("no dl"),
            LocalDraw, "c0ffee", devtoolsHash,
            meshRender: (_, _) => Task.FromResult<Civ13.Launcher.ViewRender.RenderResult?>(
                new Civ13.Launcher.ViewRender.RenderResult(200, System.Text.Encoding.ASCII.GetBytes("bad-bytes"), null)));
        var fbBadMagic = await badMagicRenderer.Render(validDump, CancellationToken.None);
        Require(fbBadMagic.Status == 200 && fbBadMagic.Png!.SequenceEqual(localPng) && localNodeCalls == 1,
            "ViewRenderer rejects bad remote PNG signature and falls back locally");

        var errorRenderer = new Civ13.Launcher.ViewRender.ViewRenderer(
            renderToolsLauncher, game, () => "/fake/node", (_, _) => throw new IOException("no dl"),
            LocalDraw, "c0ffee", devtoolsHash,
            meshRender: (_, _) => throw new IOException("remote render offline"));
        var fbErr = await errorRenderer.Render(validDump, CancellationToken.None);
        Require(fbErr.Status == 200 && fbErr.Png!.SequenceEqual(localPng) && localNodeCalls == 2,
            "ViewRenderer falls back locally when remote render fails");

        var svcGroupRoot = Path.Combine(dir, "svc-group");
        Directory.CreateDirectory(svcGroupRoot);
        var plainRenderer = new Civ13.Launcher.ViewRender.ViewRenderer(
            renderToolsLauncher, game, () => "/fake/node", (_, _) => throw new IOException("no dl"),
            LocalDraw, "c0ffee", devtoolsHash);
        using (var svc = new Civ13.Launcher.ViewRender.RenderService(
            svcGroupRoot, plainRenderer, () => true,
            meshRender: (_, _) => Task.FromResult<Civ13.Launcher.ViewRender.RenderResult?>(
                new Civ13.Launcher.ViewRender.RenderResult(200, goodPng, null)))) {
            svc.Start();
            using var httpClient = new TcpClient();
            await httpClient.ConnectAsync("127.0.0.1", svc.Port);
            var httpStream = httpClient.GetStream();
            var head = System.Text.Encoding.ASCII.GetBytes(
                $"POST /render HTTP/1.1\r\nHost: 127.0.0.1:{svc.Port}\r\nAuthorization: Bearer {svc.Token}\r\nContent-Length: {validDump.Length}\r\n\r\n");
            await httpStream.WriteAsync(head);
            await httpStream.WriteAsync(validDump);
            using var respMs = new MemoryStream();
            await httpStream.CopyToAsync(respMs);
            var respBytes = respMs.ToArray();
            var sep = respBytes.AsSpan().IndexOf("\r\n\r\n"u8);
            var respHead = System.Text.Encoding.ASCII.GetString(respBytes, 0, sep);
            var respBody = respBytes[(sep + 4)..];
            Require(respHead.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal)
                && respBody.SequenceEqual(goodPng) && localNodeCalls == 2,
                "RenderService serves remote meshRender PNG without hitting local node");
            svc.Stop();
        }

        Console.WriteLine($"PASS local mesh: {assertions} assertions; host.json mesh, PHP choice, serve argv, loopback status/doctor/shutdown, --mesh-serve, portable PHP fallback, --mesh CLI, tab helpers, WAN panel bridge, sidecar delegation.");
        return assertions;
    }

    private sealed class ServeFakeRunner(Func<string> json) : Civ13.ServerManagement.Manager.IHostRunner {
        public Task<Civ13.ServerManagement.Manager.HostReply> Run(string script, IReadOnlyList<string> args, TimeSpan limit, CancellationToken ct) =>
            Task.FromResult(new Civ13.ServerManagement.Manager.HostReply(0, JsonDocument.Parse(json()).RootElement.Clone(), "", false));
    }

    private sealed class InlineMeshClient(Func<string, JsonObject?, MeshReply> handler) : IMeshClient {
        public Task<MeshReply> Request(string op, JsonObject? fields = null, byte[]? payload = null, CancellationToken ct = default) =>
            Task.FromResult(handler(op, fields));
    }

    private sealed class InlinePayloadMeshClient(Func<string, JsonObject?, byte[]?, MeshReply> handler) : IMeshClient {
        public Task<MeshReply> Request(string op, JsonObject? fields = null, byte[]? payload = null, CancellationToken ct = default) =>
            Task.FromResult(handler(op, fields, payload));
    }
}
