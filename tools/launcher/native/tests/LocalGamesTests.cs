using Civ13.Launcher;

// shard_group.py games / game-on / game-off: argv, answers, what each button may do and the guide addresses of the
// Games tab. Process starts are not run; this suite launches nothing.
static class LocalGamesTests {
    public static int Run(string root) {
        var assertions = 0;
        void Require(bool condition, string message) {
            assertions++;
            if (!condition) throw new Exception("Local games contract: " + message);
        }
        void Refuses(Action action, string message) {
            var refused = false;
            try { action(); } catch (ArgumentException) { refused = true; }
            Require(refused, message);
        }
        var dir = Path.Combine(root, "local-games");
        Directory.CreateDirectory(dir);
        var group = new HostGroup(Path.Combine(dir, "earth.json"), Path.Combine(dir, "shard_group.py"), Path.Combine(dir, "deploy.bat"), Path.Combine(dir, "restart-host.bat"));
        var control = new HostControl(Path.Combine(dir, "python.exe"), Path.Combine(dir, "gaia_host.py"), Path.Combine(dir, "gaia.json"), group);
        string[] common = ["-I", "-B", group.ShardScript, "--config", group.Config];

        var list = LocalGames.Step(control, "games");
        Require(list.ArgumentList.SequenceEqual([.. common, "games"]) && LocalHosting.LimitOf(list) == LocalHosting.StatusLimit, "games argv");
        var plan = LocalGames.Step(control, "game-on", "deep-crew");
        Require(plan.ArgumentList.SequenceEqual([.. common, "game-on", "--game", "deep-crew"]) && LocalHosting.LimitOf(plan) == LocalHosting.RequestLimit, "plan argv");
        var apply = LocalGames.Step(control, "game-on", "deep-crew", true);
        Require(apply.ArgumentList.SequenceEqual([.. common, "game-on", "--game", "deep-crew", "--apply"]) && LocalHosting.LimitOf(apply) == LocalHosting.LongLimit, "apply argv");
        Require(LocalGames.Step(control, "game-off", "tdm", true).ArgumentList.TakeLast(4).SequenceEqual(["game-off", "--game", "tdm", "--apply"]), "off argv");
        Refuses(() => LocalGames.Step(control, "stop"), "another action");
        Refuses(() => LocalGames.Step(control, "game-on"), "a switch without a game");
        Refuses(() => LocalGames.Step(control, "games", "tdm"), "a list of one game");
        Refuses(() => LocalGames.Step(control, "games", null, true), "a list that applies");
        foreach (var bad in new[] { "--apply", "Tdm", "../tdm", "tdm#x", "", "a b" }) {
            Refuses(() => LocalGames.Step(control, "game-off", bad), "game id " + bad);
            Refuses(() => LocalGames.GuideUrl(bad), "guide for " + bad);
        }

        Require(LocalGames.GuideUrl("deep-crew", "Troubleshooting") == "https://github.com/Civ13/Civ13/blob/master/docs/hosting/deep-crew.md#troubleshooting", "guide part");
        Require(LocalGames.GuideUrl("extraction", "Setup") == "https://github.com/Civ13/Civ13/blob/master/docs/hosting/extraction.md#setup", "extraction guide part");
        Require(LocalGames.GuideUrl("titanfall", "Setup") == "https://github.com/Civ13/Civ13/blob/master/docs/hosting/titanfall.md#setup", "titanfall guide part");
        Require(LocalGames.Step(control, "game-on", "extraction", true).ArgumentList.TakeLast(4).SequenceEqual(["game-on", "--game", "extraction", "--apply"]), "extraction on argv");
        Require(LocalGames.Step(control, "game-on", "titanfall", true).ArgumentList.TakeLast(4).SequenceEqual(["game-on", "--game", "titanfall", "--apply"]), "titanfall on argv");
        Require(LocalGames.GuideUrl(null) == "https://github.com/Civ13/Civ13/blob/master/docs/hosting/README.md", "guide index");
        Require(LocalGames.GuideParts.SequenceEqual(["Setup", "Management", "Configuration", "Troubleshooting"]), "guide parts");
        Refuses(() => LocalGames.GuideUrl("tdm", "Secrets"), "an unknown guide part");

        const string answer = """
            a line of git output
            {"ok":true,"games":[
            {"id":"main-world","name":"Main world","about":"The world.","kind":"main","enabled":true,"set_up":true,"state":"main","port":1714,"players":null,"problem":null,"worlds":[],"config":"C:/earth.json"},
            {"id":"tdm","name":"Barracks\nand Battle","about":"Team battles.","kind":"server","enabled":true,"set_up":true,"state":"running","port":1961,"players":14,"problem":null,"worlds":[
              {"id":"barracks","name":"Barracks","port":1961,"front":true,"state":"awake","busy":false,"action":"start","phase":"done","players":4,"answers":true,"error":null},
              {"id":"battle","name":"Battle","port":1962,"front":false,"state":"awake","busy":true,"action":"stop","phase":"saving","players":10,"answers":true,"error":null}],"config":"C:/tdm.json"},
            {"id":"outbreak","name":"Outbreak","about":"The dead.","kind":"server","enabled":false,"set_up":true,"state":"running","port":1921,"players":0,"problem":"It is switched off, but Outbreak still runs.","worlds":[],"config":"C:/o.json"},
            {"id":"station","name":"Station","about":"Space.","kind":"server","enabled":false,"set_up":true,"state":"off","port":1901,"players":null,"problem":null,"worlds":[]},
            {"id":"fortress","name":"Fortress","about":"Dwarves.","kind":"server","enabled":true,"set_up":true,"state":"stopped","port":2001,"players":null,"problem":null,"worlds":[]},
            {"id":"hotel","name":"Hotel Delphine","about":"A hotel.","kind":"server","enabled":true,"set_up":true,"state":"running","port":2021,"players":2,"problem":null,"worlds":[
              {"id":"hotel","name":"Hotel Delphine","port":2021,"front":true,"state":"awake","busy":false,"action":"start","phase":"done","players":2,"answers":true,"error":null}],"config":"C:/hotel.json"},
            {"id":"deep-crew","name":"Deep Crew","about":"The sea.","kind":"server","enabled":false,"set_up":false,"state":"not_set_up","port":null,"players":null,"problem":null,"worlds":[]},
            {"id":"--apply","name":"Bad"}, 7]}
            """;
        // The script answers on one line.
        var games = LocalGames.ParseGames(0, answer.Split('\n')[0] + "\n" + string.Concat(answer.Split('\n').Skip(1).Select(line => line.Trim())));
        Require(games is { Ok: true, Games.Count: 7 }, "games parsed, bad ids left out: " + games.Error);
        HostedGame Game(string id) => games.Games.Single(game => game.Id == id);
        Require(Game("main-world") is { IsMain: true, CanSwitchOn: false, CanSwitchOff: false, SwitchText: "Main world" }, "the main world is never switched");
        Require(Game("tdm") is { Name: "Barracks and Battle", CanSwitchOn: false, CanSwitchOff: true, SwitchText: "On", StateText: "Running", PortText: "1961", PlayersText: "14" }, "a running game");
        Require(Game("tdm").Describe().Replace("\r", "") == "Team battles.\nBarracks, port 1961: running, 4 playing\nBattle, port 1962: stopping, 10 playing", "worlds: " + Game("tdm").Describe());
        Require(Game("outbreak") is { CanSwitchOn: true, CanSwitchOff: true, SwitchText: "Off" }, "one that is off but still runs can be stopped again");
        Require(Game("station") is { CanSwitchOn: true, CanSwitchOff: false, StateText: "Stopped" }, "one that is off");
        Require(Game("fortress") is { CanSwitchOn: true, CanSwitchOff: true, StateText: "Not running" }, "one that is on but down");
        Require(Game("hotel") is { Kind: "server", CanSwitchOn: false, CanSwitchOff: true, SwitchText: "On", StateText: "Running", PortText: "2021", PlayersText: "2", Config: "C:/hotel.json" }, "standalone hotel");
        Require(Game("deep-crew") is { CanSwitchOn: true, CanSwitchOff: false, SwitchText: "Not set up", PortText: "" }, "one that is not set up");
        Require(!(Game("tdm") with { State = "stopping" }).CanSwitchOff && (Game("tdm") with { State = "starting" }) is { CanSwitchOn: false, CanSwitchOff: true }, "one on its way");
        Require(games.Describe() == "3 of 6 games switched on: Barracks and Battle, Fortress, Hotel Delphine. Look at Outbreak.", "summary: " + games.Describe());

        foreach (var old in new[] { "games", "game-on", "game-off" }) {
            var output = $"usage: shard_group.py\nshard_group.py: error: argument action: invalid choice: '{old}' (choose from 'status')";
            Require(!LocalGames.ParseGames(2, output).Ok && LocalGames.ParseGames(2, output).Describe().Contains("older than the Games tab"), "an older checkout's list");
            Require(LocalGames.ParseSwitch(2, output) is { Plan.Ok: false, RestartHost: false } && LocalGames.ParseSwitch(2, output).Plan.Error!.Contains("Save, update and restart"), "an older checkout's switch");
        }
        Require(LocalGames.ParseGames(1, "{\"ok\":false,\"refused\":\"ask the main group\"}").Describe() == "ask the main group", "refused list");
        Require(!LocalGames.ParseGames(0, "{\"ok\":true,\"games\":[]}").Ok && !LocalGames.ParseGames(0, "").Ok && !LocalGames.ParseGames(0, "{oops").Ok, "empty and broken lists");

        var asked = LocalGames.ParseSwitch(0, "{\"ok\":true,\"game\":\"tdm\",\"accepted\":false,\"plan\":{\"already\":false,\"steps\":[\"Stop Barracks.\"],\"problems\":[],\"warnings\":[\"3 players are on it now.\"]}}");
        Require(asked is { Plan: { Ok: true, Accepted: false, Already: false }, RestartHost: false } && GroupPorts.Describe(asked.Plan).Contains("3 players are on it now."), "plan");
        var on = LocalGames.ParseSwitch(0, "{\"ok\":true,\"game\":\"tdm\",\"accepted\":true,\"starting\":{\"barracks\":\"requested\"},\"refused\":{},\"restart_host\":true,\"plan\":{\"already\":false,\"steps\":[],\"problems\":[],\"warnings\":[]}}");
        Require(on is { RestartHost: true, Refused.Count: 0 } && LocalGames.Describe("TDM", true, on) == "TDM is switched on.", "switched on");
        var part = LocalGames.ParseSwitch(0, "{\"ok\":true,\"game\":\"tdm\",\"accepted\":true,\"stopping\":{},\"refused\":{\"battle\":\"it is busy\"},\"plan\":{\"already\":false,\"steps\":[]}}");
        Require(LocalGames.Describe("TDM", false, part) == "TDM is switched off, but not everything stopped: battle: it is busy", "a refused stop is told: " + LocalGames.Describe("TDM", false, part));
        var hotel = LocalGames.ParseSwitch(0, "{\"ok\":true,\"game\":\"hotel\",\"accepted\":true,\"config_apply\":{\"done\":[],\"refused\":{\"tutorial\":\"not set up\"}},\"plan\":{\"already\":false,\"steps\":[]}}");
        Require(hotel.Refused.Single() == "tutorial: not set up", "the hotel's refusal is told");
        var no = LocalGames.ParseSwitch(1, "{\"ok\":false,\"refused\":\"Battle is busy (update)\"}");
        Require(LocalGames.Describe("TDM", false, no) == "TDM was not switched off: Battle is busy (update)", "refusal");

        ProcessStartInfoSeen seen = new();
        LocalGames.Read(control, step => { seen.Last = step; return (0, "{\"ok\":true,\"games\":[]}"); });
        Require(seen.Last!.ArgumentList[^1] == "games", "Read only lists");
        LocalGames.Switch(control, "station", false, false, step => { seen.Last = step; return (0, "{}"); });
        Require(seen.Last!.ArgumentList.TakeLast(3).SequenceEqual(["game-off", "--game", "station"]), "asking applies nothing");
        Console.WriteLine($"PASS local games: {assertions} assertions; games/game-on/game-off argv, answers, buttons and guide links of the Games tab.");
        return assertions;
    }

    private sealed class ProcessStartInfoSeen { public System.Diagnostics.ProcessStartInfo? Last; }
}
