using Civ13.Launcher;

// control.php commands and their JSON answers, the shared check-update parser and the log tail.
// Process starts are not run; this suite launches nothing.
static class LocalBotTests {
    public static int Run(string root) {
        var assertions = 0;
        void Require(bool condition, string message) {
            assertions++;
            if (!condition) throw new Exception("Local bot contract: " + message);
        }
        var dir = Path.Combine(root, "local-bot");
        Directory.CreateDirectory(dir);
        var bot = new HostBot(Path.Combine(dir, "php.exe"), Path.Combine(dir, "bot & spaces"), Path.Combine(dir, "profile.json"), 25565);

        foreach (var action in LocalBot.Actions) {
            var step = LocalBot.Control(bot, action);
            Require(step.FileName == bot.Php && step.WorkingDirectory == bot.Root && !step.UseShellExecute && step.CreateNoWindow &&
                step.ArgumentList.SequenceEqual(new[] { "scripts/windows/control.php", action, bot.Profile }), action + " argv changed");
            Require(step.RedirectStandardError && step.RedirectStandardOutput == (action != "start") && step.RedirectStandardInput == (action != "start"), action + " capture changed");
        }
        try { LocalBot.Control(bot, "reloadconfig"); throw new Exception("unsupported bot action accepted"); } catch (ArgumentException) { assertions++; }
        Require(LocalHosting.ControlActions.Contains("check-update"), "server check-update action missing");

        var status = LocalBot.ParseStatus(0, "{\"ok\":true,\"running\":true,\"stop_pending\":false,\"reload_pending\":false,\"state_dir\":\"D:/s\",\"stdout_log\":\"D:/s/stdout.log\",\"stderr_log\":\"D:/s/stderr.log\"}\n");
        Require(status is { Ok: true, Running: true, StopPending: false, StdoutLog: "D:/s/stdout.log", StderrLog: "D:/s/stderr.log" }, "status not read");
        status = LocalBot.ParseStatus(0, "{\"ok\":true,\"running\":false,\"stop_pending\":true}");
        Require(status is { Ok: true, Running: false, StopPending: true, StdoutLog: null }, "pending stop not read");
        status = LocalBot.ParseStatus(1, "Portable control failed: Usage: php control.php check|start|stop|update ABSOLUTE_PROFILE\n");
        Require(!status.Ok && status.Error!.StartsWith("Usage:"), "old bot without status not reported: " + status.Error);
        status = LocalBot.ParseStatus(1, "{\"ok\":false,\"error\":\"Profile unreadable\"}\nPortable control failed: Profile unreadable");
        Require(!status.Ok && status.Error == "Profile unreadable", "status failure not read");
        Require(LocalBot.FailureText(1, "") == "exit 1", "empty failure text");

        var check = UpdateCheck.Parse("bot", 0, "warning\n{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"2222222bbbb\",\"behind\":3,\"can_update\":true,\"reason\":\"\",\"fresh\":true,\"running\":true}");
        Require(check is { Ok: true, HasUpdate: true, CanUpdate: true, Behind: 3 } && check.Describe() == "Update available: 3 new commits (1111111 -> 2222222).", "bot update: " + check.Describe());
        check = UpdateCheck.Parse("bot", 0, "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"2222222bbbb\",\"behind\":1,\"can_update\":false,\"reason\":\"local edits retained (update needs a clean checkout): M composer.lock\"}");
        Require(check is { HasUpdate: true, CanUpdate: false } && check.Describe().EndsWith("Local edits retained (update needs a clean checkout): M composer.lock."), "blocked bot update: " + check.Describe());
        Require(check.Announce(group: true) == "Civilizationbot: " + check.Describe(), "bot line: " + check.Announce(true));
        // The bot's own up-to-date answer (DefaultBranchGuard::check) is a finished check, not an incomplete one.
        check = UpdateCheck.Parse("bot", 0, "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"1111111aaaa\",\"behind\":0,\"can_update\":false,\"reason\":\"already up to date\",\"fresh\":true}");
        Require(check is { Ok: true, HasUpdate: false, IsIncomplete: false } && check.Describe() == "Up to date (1111111).", "bot up to date: " + check.Describe());
        check = UpdateCheck.Parse("bot", 0, "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"\",\"behind\":0,\"can_update\":false,\"reason\":\"origin/main could not be fetched\",\"fresh\":false}");
        Require(check.IsIncomplete && check.Describe() == "Check incomplete: Origin/main could not be fetched.", "bot incomplete: " + check.Describe());
        check = UpdateCheck.Parse("server", 0, "{\"ok\": true, \"component\": \"server\", \"current\": \"abcdef0123\", \"available\": \"abcdef0123\", \"behind\": 0, \"can_update\": false, \"reason\": \"up to date\"}");
        Require(check is { Ok: true, HasUpdate: false } && check.Describe() == "Up to date (abcdef0).", "server up to date: " + check.Describe());
        const string unknownBuild = """
            {"ok":true,"component":"server","current":null,"available":"abcdef0123","behind":0,"can_update":false,"reason":"the installed build is unknown","regions":{"gaia":{"behind":0,"can_update":false,"reason":"the installed build is unknown"},"moon":{"behind":0,"can_update":false,"reason":"up to date"}}}
            """;
        check = UpdateCheck.Parse("server", 0, unknownBuild);
        Require(check is { Ok: true, HasUpdate: false, CanUpdate: false } && check.Describe() == "Check incomplete: The installed build is unknown.",
            "an unknown installed build was reported as current: " + check.Describe());
        const string groupStatus = """{"ok":true,"regions":{"gaia":{"state":"awake"},"moon":{"state":"awake"}}}""";
        var cards = HostBoard.Regions(groupStatus, HostBoard.RegionsBehind(unknownBuild));
        Require(cards[0] is { Id: "gaia", Build: RegionBuild.Unknown, BuildText: "Not checked" }
            && cards[1] is { Id: "moon", Build: RegionBuild.Current, BuildText: "Up to date" },
            "an unverified zero hid the unknown build on the host board");
        check = UpdateCheck.Parse("server", 0, "{\"ok\": true, \"component\": \"server\", \"current\": \"abcdef0123\", \"available\": \"9876543210\", \"behind\": 1, \"can_update\": false, \"reason\": \"stop the server before updating\"}");
        Require(check is { HasUpdate: true, CanUpdate: false } && check.Describe() == "Update available: 1 new commit (abcdef0 -> 9876543). Stop the server before updating.", "running server: " + check.Describe());
        // A group's save, update and restart stops the worlds itself, so only this reason may be passed over.
        Require(check.OnlyNeedsStop && check.Describe(withReason: false) == "Update available: 1 new commit (abcdef0 -> 9876543).", "running server deploy: " + check.Describe(false));
        Require(!UpdateCheck.Parse("server", 0, "{\"ok\": true, \"component\": \"server\", \"current\": \"a\", \"available\": \"b\", \"behind\": 2, \"can_update\": false, \"reason\": \"another action is still running; stop the server before updating\"}").OnlyNeedsStop,
            "a busy group counted as only running");
        Require(!UpdateCheck.Parse("server", 0, "{\"ok\": true, \"component\": \"server\", \"current\": \"a\", \"available\": \"a\", \"behind\": 0, \"can_update\": false, \"reason\": \"up to date\"}").OnlyNeedsStop,
            "an up-to-date server offered a deploy");
        // A group joins its regions' reasons; when every one is a running world a deploy still runs.
        var joined = UpdateCheck.Parse("server", 0, "{\"ok\": true, \"component\": \"server\", \"current\": \"57fbe25aaaa\", \"available\": \"26bec18bbbb\", \"behind\": 355, \"can_update\": false, \"reason\": \"stop the region before updating; stop the server before updating\"}");
        Require(joined.OnlyNeedsStop, "running regions' joined reasons held back the deploy");
        // The group's log line never tells the operator to stop "the server" (host.json's port is the Gateway's).
        Require(joined.Announce(group: true) == "Regions: Update available: 355 new commits (57fbe25 -> 26bec18). Use Save, update and restart on the Updates or Host server tab.",
            "group update line: " + joined.Announce(true));
        Require(check.Announce(group: false) == "Server: Update available: 1 new commit (abcdef0 -> 9876543). Stop the server before updating.", "single server line: " + check.Announce(false));
        var busyGroup = UpdateCheck.Parse("server", 0, "{\"ok\": true, \"component\": \"server\", \"current\": \"a\", \"available\": \"b\", \"behind\": 2, \"can_update\": false, \"reason\": \"another action is still running\"}");
        Require(busyGroup.Announce(true) == "Regions: Update available: 2 new commits (a -> b). Another action is still running.", "busy group line: " + busyGroup.Announce(true));
        check = UpdateCheck.Parse("server", 0, "{\"ok\": true, \"component\": \"server\", \"current\": \"a\", \"available\": \"b\", \"behind\": 2, \"can_update\": true, \"reason\": null}");
        Require(check is { HasUpdate: true, CanUpdate: true, Reason: null }, "server null reason");
        check = UpdateCheck.Parse("server", 1, "{\"ok\": false, \"component\": \"server\", \"error\": \"git fetch failed\"}");
        Require(!check.Ok && !check.HasUpdate && check.Describe() == "Check failed: git fetch failed", "failed check: " + check.Describe());
        Require(!UpdateCheck.Parse("server", 0, "{\"ok\":true,\"component\":\"bot\",\"behind\":5}").Ok, "another component's answer accepted");
        Require(!UpdateCheck.Parse("bot", 2, "Traceback").Ok, "garbage accepted");
        Require(UpdateCheck.Parse("bot", 0, "{\"ok\":true,\"component\":\"bot\",\"behind\":-4}").Behind == 0, "negative behind accepted");

        var log = Path.Combine(dir, "stdout.log");
        File.WriteAllText(log, "");
        Require(LocalBot.Tail(Path.Combine(dir, "missing.log")) == "" && LocalBot.Tail(log) == "", "empty or missing log");
        using (var writer = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) {
            var bytes = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 200).Select(i => $"line {i}\n")));
            writer.Write(bytes);
            writer.Flush();
            // The bot keeps its log open for writing; the tail must still read it.
            var tail = LocalBot.Tail(log, 100);
            var lines = tail.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Require(lines.Length > 0 && lines.All(line => line.StartsWith("line ")) && lines[^1] == "line 199", "tail did not start on a whole line: " + tail);
            Require(LocalBot.Tail(log).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length == 200, "short log not read whole");
        }
        const string lastLine = "latest café\n";
        File.WriteAllText(log, "older event\r\n" + lastLine);
        var lineBytes = System.Text.Encoding.UTF8.GetByteCount(lastLine);
        Require(LocalBot.Tail(log, lineBytes) == "latest café" + Environment.NewLine,
            "tail dropped a complete line at the byte boundary");
        // Forced stop matches only this bot's supervisor and bot.php, by command line, whatever the slashes or case.
        Require(LocalBot.MatchesBot(bot, "\"C:\\php\\php.exe\" scripts/windows/control.php start " + bot.Profile.Replace("\\", "/")), "supervisor");
        Require(LocalBot.MatchesBot(bot, "\"C:\\php\\php.exe\" \"" + Path.Combine(bot.Root, "BOT.php").Replace("\\", "/") + "\""), "bot.php, any case");
        Require(!LocalBot.MatchesBot(bot, "php.exe scripts/windows/control.php start D:/other/profile.json"), "another bot's supervisor");
        Require(!LocalBot.MatchesBot(bot, "php.exe scripts/windows/control.php status " + bot.Profile.Replace("\\", "/")), "a status call");
        Require(!LocalBot.MatchesBot(bot, null) && !LocalBot.MatchesBot(bot, ""), "no command line");
        Require(LocalBot.BotImages.Contains("php.exe"), "forced stop ends PHP only");
        Console.WriteLine($"PASS local bot: {assertions} assertions; control.php argv per action, status/check-update parsing for old and new bots, shared server/bot update check, open-log tail.");
        // Log level: info by default, saved in the profile with every other field kept, no BOM.
        var levelProfile = Path.Combine(dir, "level-profile.json");
        File.WriteAllText(levelProfile, "{\"schema\":\"civilizationbot.portable.v1\",\"root\":\"D:/Bot\",\"http_port\":25565,\"servers\":{\"test\":{\"name\":\"Gaia – é\"}}}");
        Require(LocalBot.ReadLogLevel(levelProfile) == "info", "missing log_level reads as info");
        Require(LocalBot.ReadLogLevel(Path.Combine(dir, "no-such-profile.json")) == "info", "unreadable profile reads as info");
        LocalBot.WriteLogLevel(levelProfile, "warning");
        Require(LocalBot.ReadLogLevel(levelProfile) == "warning", "log_level saved");
        var saved = File.ReadAllBytes(levelProfile);
        Require(saved.Length > 3 && !(saved[0] == 0xEF && saved[1] == 0xBB && saved[2] == 0xBF), "profile written without a BOM");
        using (var reread = System.Text.Json.JsonDocument.Parse(saved)) {
            var json = reread.RootElement;
            Require(json.GetProperty("schema").GetString() == "civilizationbot.portable.v1" && json.GetProperty("http_port").GetInt32() == 25565 &&
                json.GetProperty("servers").GetProperty("test").GetProperty("name").GetString() == "Gaia – é", "other profile fields kept");
        }
        Require(!File.Exists(levelProfile + ".tmp"), "temporary profile removed");
        try { LocalBot.WriteLogLevel(levelProfile, "verbose"); throw new Exception("unknown level accepted"); } catch (ArgumentException) { assertions++; }
        File.WriteAllText(levelProfile, "{\"log_level\":\"LOUD\"}");
        Require(LocalBot.ReadLogLevel(levelProfile) == "info", "unknown log_level reads as info");
        File.WriteAllText(levelProfile, "{\"log_level\":\" Debug \"}");
        Require(LocalBot.ReadLogLevel(levelProfile) == "debug", "log_level case and spaces");

        // Start when the launcher opens: off unless the file says "enabled": true; only a readable "not running" starts.
        var autoRoot = Path.Combine(dir, "autostart");
        Require(!BotAutoStart.Enabled(autoRoot), "auto-start on with no file (folder missing)");
        BotAutoStart.Set(autoRoot, true);
        Require(BotAutoStart.Enabled(autoRoot) && File.ReadAllText(Path.Combine(autoRoot, BotAutoStart.FileName)) == "{\"enabled\":true}", "auto-start not saved");
        BotAutoStart.Set(autoRoot, false);
        Require(!BotAutoStart.Enabled(autoRoot), "auto-start not turned off");
        foreach (var junk in new[] { "", "not json", "[]", "{\"enabled\":\"true\"}", "{\"enabled\":1}" }) {
            File.WriteAllText(Path.Combine(autoRoot, BotAutoStart.FileName), junk);
            Require(!BotAutoStart.Enabled(autoRoot), "unreadable auto-start file read as on: " + junk);
        }
        var stopped = new BotStatus(true, false, false, null, null, null);
        Require(BotAutoStart.ShouldStart(true, stopped), "stopped bot not started on open");
        Require(!BotAutoStart.ShouldStart(false, stopped), "started with the box unticked");
        Require(!BotAutoStart.ShouldStart(true, stopped with { Running = true }), "started a running bot");
        Require(!BotAutoStart.ShouldStart(true, stopped with { StopPending = true }), "started past a stop request");
        Require(!BotAutoStart.ShouldStart(true, stopped with { Ok = false, Error = "Usage" }), "started on an unreadable status");
        Require(!BotAutoStart.ShouldStart(true, null), "started with no status");

        // Automatic bot updates: enabled with bot restarts by default when missing or unreadable, persisted atomically.
        var updateRoot = Path.Combine(dir, "autoupdate");
        Require(BotAutoUpdate.Load(updateRoot) == BotAutoUpdate.Settings.Default && BotAutoUpdate.Settings.Default is { Enabled: true, AllowRestart: true },
            "auto-update with restarts must be enabled by default");
        BotAutoUpdate.Save(updateRoot, new BotAutoUpdate.Settings(true, false));
        Require(BotAutoUpdate.Load(updateRoot) == new BotAutoUpdate.Settings(true, false)
            && File.ReadAllText(Path.Combine(updateRoot, BotAutoUpdate.FileName)) == "{\"enabled\":true,\"allow_restart\":false}",
            "stopped-only auto-update not saved");
        BotAutoUpdate.Save(updateRoot, new BotAutoUpdate.Settings(false, false));
        Require(BotAutoUpdate.Load(updateRoot) == new BotAutoUpdate.Settings(false, false), "auto-update off not saved");
        BotAutoUpdate.Save(updateRoot, new BotAutoUpdate.Settings(true, true));
        Require(BotAutoUpdate.Load(updateRoot) == new BotAutoUpdate.Settings(true, true), "auto-update on not saved");
        foreach (var junk in new[] { "", "not json", "[]", "{\"enabled\":\"no\",\"allow_restart\":0}" }) {
            File.WriteAllText(Path.Combine(updateRoot, BotAutoUpdate.FileName), junk);
            Require(BotAutoUpdate.Load(updateRoot) == BotAutoUpdate.Settings.Default, "unreadable auto-update file disabled defaults: " + junk);
        }
        Require(BotAutoUpdate.ShouldUpdateBeforeStart(BotAutoUpdate.Settings.Default, stopped)
            && BotAutoUpdate.ShouldUpdateBeforeStart(new BotAutoUpdate.Settings(true, false), stopped)
            && !BotAutoUpdate.ShouldUpdateBeforeStart(new BotAutoUpdate.Settings(false, false), stopped)
            && !BotAutoUpdate.ShouldUpdateBeforeStart(BotAutoUpdate.Settings.Default, stopped with { Running = true })
            && !BotAutoUpdate.ShouldUpdateBeforeStart(BotAutoUpdate.Settings.Default, stopped with { StopPending = true }),
            "before-start update eligibility");
        var readyUpdate = UpdateCheck.Parse("bot", 0, "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"2222222bbbb\",\"behind\":2,\"can_update\":true,\"reason\":\"\"}");
        var dirtyUpdate = UpdateCheck.Parse("bot", 0, "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"2222222bbbb\",\"behind\":2,\"can_update\":false,\"reason\":\"local edits retained\"}");
        var currentUpdate = UpdateCheck.Parse("bot", 0, "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"1111111aaaa\",\"behind\":0,\"can_update\":false,\"reason\":\"already up to date\"}");
        var running = stopped with { Running = true };
        Require(BotAutoUpdate.ShouldApplyBackgroundUpdate(BotAutoUpdate.Settings.Default, readyUpdate, running), "default auto-update restarts running bot");
        Require(BotAutoUpdate.ShouldApplyBackgroundUpdate(BotAutoUpdate.Settings.Default, readyUpdate, stopped), "default auto-update updates stopped bot");
        Require(!BotAutoUpdate.ShouldApplyBackgroundUpdate(new BotAutoUpdate.Settings(true, false), readyUpdate, running)
            && BotAutoUpdate.ShouldApplyBackgroundUpdate(new BotAutoUpdate.Settings(true, false), readyUpdate, stopped),
            "stopped-only auto-update must not restart a running bot");
        Require(!BotAutoUpdate.ShouldApplyBackgroundUpdate(new BotAutoUpdate.Settings(false, true), readyUpdate, stopped), "disabled auto-update applied");
        Require(!BotAutoUpdate.ShouldApplyBackgroundUpdate(BotAutoUpdate.Settings.Default, dirtyUpdate, stopped), "dirty checkout attempted background update");
        Require(!BotAutoUpdate.ShouldApplyBackgroundUpdate(BotAutoUpdate.Settings.Default, currentUpdate, running), "up-to-date bot restarted");
        Require(!BotAutoUpdate.ShouldApplyBackgroundUpdate(BotAutoUpdate.Settings.Default, readyUpdate, running with { StopPending = true }), "pending stop bypassed");
        Require(!BotAutoUpdate.ShouldApplyBackgroundUpdate(BotAutoUpdate.Settings.Default, readyUpdate, running with { Ok = false }), "unverified status triggered background update");

        // ParseUpdate and TryAutoUpdate: detects fast-forwarded commits, no-op current commits, and non-fatal refusals.
        var ffAttempt = LocalBot.ParseUpdate(0, "{\"branch\":\"main\",\"commit\":\"2222222bbbb\",\"before\":\"1111111aaaa\"}\n");
        Require(ffAttempt is { Ok: true, Updated: true } && ffAttempt.Describe() == "Civilizationbot updated (1111111 -> 2222222).", "ff update parse: " + ffAttempt.Describe());
        var sameAttempt = LocalBot.ParseUpdate(0, "{\"branch\":\"main\",\"commit\":\"1111111aaaa\",\"before\":\"1111111aaaa\"}\n");
        Require(sameAttempt is { Ok: true, Updated: false } && sameAttempt.Describe() == "Civilizationbot is up to date (1111111).", "same commit parse: " + sameAttempt.Describe());
        var refusedAttempt = LocalBot.ParseUpdate(1, "Portable control failed: Default branch guard refused: local source edits retained\n");
        Require(refusedAttempt is { Ok: false, Updated: false } && refusedAttempt.Describe() == "Civilizationbot auto-update skipped: Default branch guard refused: local source edits retained.",
            "refused update parse: " + refusedAttempt.Describe());
        var thrownAttempt = LocalBot.TryAutoUpdate(bot, _ => throw new IOException("git offline"));
        Require(thrownAttempt is { Ok: false, Updated: false } && thrownAttempt.Describe() == "Civilizationbot auto-update skipped: git offline.",
            "thrown auto-update did not become a safe skip");

        // Dependency-aware UpdateCheck, BotUpdateAttempt, ComposerDependencies, and LocalMesh dependency checks.
        var depOnlyCheck = UpdateCheck.Parse("bot", 0,
            "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"1111111aaaa\",\"behind\":0,\"dependency_updates\":2,\"can_update\":true,\"reason\":\"2 dependency updates available\",\"fresh\":true}");
        Require(depOnlyCheck is { Ok: true, HasUpdate: true, CanUpdate: true, Behind: 0, DependencyUpdates: 2, IsIncomplete: false }
            && depOnlyCheck.Describe() == "Update available: 2 dependency updates (1111111).",
            "dependency-only bot check: " + depOnlyCheck.Describe());
        Require(BotAutoUpdate.ShouldApplyBackgroundUpdate(BotAutoUpdate.Settings.Default, depOnlyCheck, running),
            "dependency-only bot update must trigger background auto-update");
        var commitAndDepCheck = UpdateCheck.Parse("bot", 0,
            "{\"ok\":true,\"component\":\"bot\",\"current\":\"1111111aaaa\",\"available\":\"2222222bbbb\",\"behind\":1,\"dependency_updates\":1,\"can_update\":true,\"reason\":\"\"}");
        Require(commitAndDepCheck.Describe() == "Update available: 1 new commit (1111111 -> 2222222) and 1 dependency update.",
            "commit + dependency check: " + commitAndDepCheck.Describe());
        var depOnlyAttempt = LocalBot.ParseUpdate(0, "{\"branch\":\"main\",\"commit\":\"1111111aaaa\",\"before\":\"1111111aaaa\",\"dependency_updates\":1}\n");
        Require(depOnlyAttempt is { Ok: true, Updated: true, DependencyUpdates: 1 }
            && depOnlyAttempt.Describe() == "Civilizationbot dependencies updated (1 package at 1111111).",
            "dep-only update attempt: " + depOnlyAttempt.Describe());
        var bothAttempt = LocalBot.ParseUpdate(0, "{\"branch\":\"main\",\"commit\":\"2222222bbbb\",\"before\":\"1111111aaaa\",\"dependency_updates\":2}\n");
        Require(bothAttempt is { Ok: true, Updated: true, DependencyUpdates: 2 }
            && bothAttempt.Describe() == "Civilizationbot updated (1111111 -> 2222222, 2 dependency updates).",
            "commit + dep update attempt: " + bothAttempt.Describe());

        var compDir = Path.Combine(dir, "composer-fixture");
        var compBin = Path.Combine(compDir, "bin");
        Directory.CreateDirectory(compBin);
        Directory.CreateDirectory(Path.Combine(compDir, "vendor"));
        File.WriteAllText(Path.Combine(compDir, "composer.json"), "{\"name\":\"fixture/mesh\"}");
        File.WriteAllText(Path.Combine(compDir, "vendor", "autoload.php"), "<?php return true;");
        File.WriteAllText(Path.Combine(compBin, "composer"), "#!/bin/sh\nexec php composer.phar \"$@\"\n");
        Require(ComposerDependencies.FindComposerPhar(compDir, compBin, isWindows: true) == null, "POSIX sh wrapper accepted as PHP script");
        var fakePhar = Path.Combine(compBin, "composer.phar");
        File.WriteAllText(fakePhar, "<?php echo 1;");
        Require(ComposerDependencies.FindComposerPhar(compDir, compBin, isWindows: true) == Path.GetFullPath(fakePhar), "composer.phar not discovered");
        const string sampleDryRun =
            "Lock file operations: 0 installs, 2 updates, 0 removals\n" +
            "  - Upgrading discord-php/http (v10.9.12 => v10.9.13)\n" +
            "  - Upgrading team-reflex/discord-php (dev-master f26644b => dev-master 40c8319)\n" +
            "Package operations: 0 installs, 2 updates, 0 removals\n" +
            "  - Upgrading discord-php/http (v10.9.12 => v10.9.13)\n" +
            "  - Upgrading team-reflex/discord-php (dev-master f26644b => dev-master 40c8319)\n";
        var ops = ComposerDependencies.ParseOperations(sampleDryRun);
        Require(ops.Count == 2 && ops[0] == "discord-php/http (v10.9.12 => v10.9.13)", "deduped composer ops: " + string.Join(", ", ops));
        var fakePhp = Path.Combine(compBin, "php.exe");
        File.WriteAllText(fakePhp, "fixture");
        var mesh = new HostMesh(true, compDir, fakePhp);
        var meshCheck = LocalMesh.CheckDependencyUpdates(mesh, null, null, null, step => {
            if (step.ArgumentList.Contains("-r")) return (0, "{\"version\":\"8.6.1\",\"sodium\":true}\n");
            Require(step.FileName == fakePhp && step.ArgumentList[0] == fakePhar && step.ArgumentList.Contains("--dry-run"), "mesh composer dry-run argv");
            return (0, sampleDryRun);
        }, fakePhar);
        Require(meshCheck is { Ok: true, Component: "mesh", HasUpdate: true, CanUpdate: true, DependencyUpdates: 2 }
            && meshCheck.Announce(false) == "Mesh node: Update available: 2 dependency updates (vendor).",
            "mesh dependency check: " + meshCheck.Announce(false));
        var meshUpdated = LocalMesh.UpdateDependencies(mesh, null, null, null, step => {
            if (step.ArgumentList.Contains("-r")) return (0, "{\"version\":\"8.6.1\",\"sodium\":true}\n");
            Require(step.FileName == fakePhp && step.ArgumentList[0] == fakePhar && step.ArgumentList.Contains("--optimize-autoloader"), "mesh composer update argv");
            return (0, sampleDryRun);
        }, fakePhar);
        Require(meshUpdated is { Ok: true, Count: 2 }, "mesh dependency update");

        return assertions;
    }
}
