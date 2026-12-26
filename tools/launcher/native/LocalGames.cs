using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Civ13.Launcher;

// The Games tab: every standalone game this host can run beside its main world, switched on and off through Civ13's
// scripts/shard-group/host_games.py (shard_group.py games / game-on / game-off). The list, the names and what each
// game is come from the script, so a game added there needs no launcher release.
public sealed record GameWorld(string Id, string Name, int Port, bool Front, string State, bool Busy, string? Action, string? Phase,
    int? Players, string? Error) {
    public string StateText =>
        Busy ? Action switch { "stop" => "stopping", "start" => "starting", { Length: > 0 } action => "busy (" + action + ")", _ => "busy" }
        : State switch { "awake" => "running", "asleep" => "asleep", "unknown" => "not known", _ => "stopped" };
}

// Kind: "main" (the world the Host server tab runs, never switched here), "server" (a group of its own), or legacy "page"
// (older Civ13 checkouts where Hotel Delphine opened inside a region). State: host_games.py's word for what it is doing.
public sealed record HostedGame(string Id, string Name, string About, string Kind, bool Enabled, bool SetUp, string State, int? Port,
    int? Players, string? Problem, IReadOnlyList<GameWorld> Worlds, string? Config) {
    public bool IsMain => Kind == "main";
    public bool InMotion => State is "starting" or "stopping" or "working";
    // Switching off a game that is switched off but still runs asks it to stop again.
    public bool CanSwitchOn => !IsMain && !InMotion && (!Enabled || State == "stopped");
    public bool CanSwitchOff => !IsMain && State != "stopping" && (Enabled || State == "running");

    public string SwitchText => IsMain ? "Main world" : Enabled ? "On" : SetUp ? "Off" : "Not set up";
    public string StateText => State switch {
        "main" => "See Host server", "not_set_up" => "", "off" => "Stopped", "starting" => "Starting", "running" => "Running",
        "working" => "Working", "asleep" => "Asleep", "stopped" => "Not running", "stopping" => "Stopping", _ => "Not known",
    };
    public string PortText => Port?.ToString(CultureInfo.InvariantCulture) ?? "";
    public string PlayersText => Players?.ToString(CultureInfo.InvariantCulture) ?? "";

    // What it is, then each world when it has more than one, under the list.
    public string Describe() {
        var text = new StringBuilder(About);
        if (Problem != null) text.AppendLine().Append(Problem);
        if (Worlds.Count > 1)
            foreach (var world in Worlds)
                text.AppendLine().Append(CultureInfo.InvariantCulture, $"{world.Name}, port {world.Port}: {world.StateText}")
                    .Append(world.Players is { } players ? $", {players} playing" : "");
        return text.ToString();
    }
}

public sealed record HostedGames(bool Ok, IReadOnlyList<HostedGame> Games, string? Error) {
    public string Describe() {
        if (!Ok) return Error ?? "No answer.";
        var others = Games.Where(game => !game.IsMain).ToList();
        var on = others.Where(game => game.Enabled).ToList();
        var text = on.Count == 0 ? $"None of the {others.Count} games is switched on beside the main world."
            : $"{on.Count} of {others.Count} games switched on: {string.Join(", ", on.Select(game => game.Name))}.";
        var trouble = others.Where(game => game.Problem != null).Select(game => game.Name).ToList();
        return trouble.Count == 0 ? text : text + " Look at " + string.Join(", ", trouble) + ".";
    }
}

// What game-on or game-off answered: its plan (nothing changed yet), or with Plan.Accepted what it did.
public sealed record GameSwitch(GroupPorts.Plan Plan, bool RestartHost, IReadOnlyList<string> Refused);

public static class LocalGames {
    // The headings every guide in Civ13's docs/hosting has (tests/gaia_host/test_host_games.py checks them).
    public static readonly IReadOnlyList<string> GuideParts = ["Setup", "Management", "Configuration", "Troubleshooting"];
    private const string Guides = "https://github.com/Civ13/Civ13/blob/master/docs/hosting/";
    private const int MaxGames = 32;
    private const string OldCheckout = "This host's copy of Civ13 is older than the Games tab. Use Save, update and restart on the Host server tab, then come back.";

    // host_games.py ids, never starting with "-" so one cannot read as an option, and safe in a guide's address.
    private static readonly Regex GameId = new("^[a-z0-9][a-z0-9-]{0,31}$");

    // The part of a game's guide a link opens. A null part is the whole guide, a null game the page about all of them.
    public static string GuideUrl(string? game, string? part = null) {
        if (game != null && !GameId.IsMatch(game)) throw new ArgumentException("Not a game id.", nameof(game));
        if (part != null && (game == null || !GuideParts.Contains(part))) throw new ArgumentException("Not a part of a guide.", nameof(part));
        return Guides + (game ?? "README") + ".md" + (part == null ? "" : "#" + part.ToLowerInvariant());
    }

    // action: "games" (read only), "game-on" or "game-off". apply: carry the plan out; without it the script only answers it.
    public static ProcessStartInfo Step(HostControl control, string action, string? game = null, bool apply = false) {
        var group = control.Group ?? throw new InvalidOperationException("No region group configured.");
        if (action is not ("games" or "game-on" or "game-off")) throw new ArgumentException("Unsupported games action.", nameof(action));
        if ((action == "games") != (game == null) || (game != null && !GameId.IsMatch(game))) throw new ArgumentException("Not a game id.", nameof(game));
        if (action == "games" && apply) throw new ArgumentException("games only lists.", nameof(apply));
        var step = new ProcessStartInfo(control.Python) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(group.ShardScript)!, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-I", "-B", group.ShardScript, "--config", group.Config, action }) step.ArgumentList.Add(argument);
        if (game != null) { step.ArgumentList.Add("--game"); step.ArgumentList.Add(game); }
        if (apply) step.ArgumentList.Add("--apply");
        // Switching on for the first time downloads and sets folders up, so it keeps the long limit.
        return step.WithLimit(action == "games" ? LocalHosting.StatusLimit : apply && action == "game-on" ? LocalHosting.LongLimit : LocalHosting.RequestLimit);
    }

    public static HostedGames Read(HostControl control, Func<ProcessStartInfo, (int Exit, string Output)>? run = null) {
        var (exit, output) = (run ?? LocalHosting.RunCaptured)(Step(control, "games"));
        return ParseGames(exit, output);
    }

    public static GameSwitch Switch(HostControl control, string game, bool on, bool apply, Func<ProcessStartInfo, (int Exit, string Output)>? run = null) {
        var (exit, output) = (run ?? LocalHosting.RunCaptured)(Step(control, on ? "game-on" : "game-off", game, apply));
        return ParseSwitch(exit, output);
    }

    public static HostedGames ParseGames(int exit, string output) {
        HostedGames Fail(string error) => new(false, [], error);
        if (IsOld(output)) return Fail(OldCheckout);
        var line = Last(output);
        if (line == null) return Fail(LocalBot.FailureText(exit, output));
        try {
            using var document = JsonDocument.Parse(line);
            var json = document.RootElement;
            if (!LocalBot.Bool(json, "ok")) return Fail(Clean(LocalBot.Str(json, "refused") ?? LocalBot.Str(json, "error") ?? $"exit {exit}", 600));
            if (!json.TryGetProperty("games", out var list) || list.ValueKind != JsonValueKind.Array) return Fail("The group script sent no games.");
            var games = new List<HostedGame>();
            foreach (var entry in list.EnumerateArray().Take(MaxGames)) {
                if (entry.ValueKind != JsonValueKind.Object || LocalBot.Str(entry, "id") is not { } id || !GameId.IsMatch(id)) continue;
                games.Add(new HostedGame(id, Text(entry, "name", 64) ?? id, Text(entry, "about", 300) ?? "", LocalBot.Str(entry, "kind") ?? "server",
                    LocalBot.Bool(entry, "enabled"), LocalBot.Bool(entry, "set_up"), LocalBot.Str(entry, "state") ?? "unknown", Port(entry), Count(entry, "players"),
                    Text(entry, "problem", 600), Worlds(entry), LocalBot.Str(entry, "config")));
            }
            return games.Count == 0 ? Fail("The group script sent no games.") : new HostedGames(true, games, null);
        } catch (JsonException) { return Fail($"exit {exit}"); }
    }

    public static GameSwitch ParseSwitch(int exit, string output) {
        if (IsOld(output)) return new GameSwitch(new GroupPorts.Plan(false, OldCheckout, false, false, [], [], [], [], false), false, []);
        var plan = GroupPorts.ParsePlan(exit, output);
        if (!plan.Ok || Last(output) is not { } line) return new GameSwitch(plan, false, []);
        using var document = JsonDocument.Parse(line);
        var refused = Refusals(document.RootElement);
        // Legacy Civ13 checkouts applied the hotel's region setting in the same step.
        if (document.RootElement.TryGetProperty("config_apply", out var applied)) refused.AddRange(Refusals(applied));
        return new GameSwitch(plan, LocalBot.Bool(document.RootElement, "restart_host"), refused);
    }

    // One line for the window after a switch.
    public static string Describe(string name, bool on, GameSwitch done) {
        if (!done.Plan.Ok) return $"{name} was not switched {(on ? "on" : "off")}: {done.Plan.Error}";
        if (done.Plan.Already) return string.Join(" ", done.Plan.Steps);
        if (!done.Plan.Accepted) return $"{name} was not switched {(on ? "on" : "off")}. {string.Join(" ", done.Plan.Problems)}".TrimEnd();
        if (done.Refused.Count > 0) return $"{name} is switched {(on ? "on, but not everything started" : "off, but not everything stopped")}: {string.Join("; ", done.Refused)}";
        return on ? $"{name} is switched on." : $"{name} is switched off. Its folder, settings and saves stay.";
    }

    private static bool IsOld(string output) =>
        new[] { "games", "game-on", "game-off" }.Any(action => output.Contains($"invalid choice: '{action}'", StringComparison.Ordinal));

    private static string? Last(string output) => output.Split('\n').Select(text => text.Trim()).LastOrDefault(text => text.StartsWith('{'));

    private static List<GameWorld> Worlds(JsonElement game) {
        var worlds = new List<GameWorld>();
        if (!game.TryGetProperty("worlds", out var list) || list.ValueKind != JsonValueKind.Array) return worlds;
        foreach (var world in list.EnumerateArray().Take(LocalHosting.MaxRegions))
            if (world.ValueKind == JsonValueKind.Object && LocalBot.Str(world, "id") is { } id && Port(world) is { } port)
                worlds.Add(new GameWorld(Clean(id, 32), Text(world, "name", 64) ?? Clean(id, 32), port, LocalBot.Bool(world, "front"), LocalBot.Str(world, "state") ?? "unknown",
                    LocalBot.Bool(world, "busy"), Text(world, "action", 32), Text(world, "phase", 64), Count(world, "players"), Text(world, "error", 300)));
        return worlds;
    }

    private static List<string> Refusals(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty("refused", out var refused) && refused.ValueKind == JsonValueKind.Object
            ? refused.EnumerateObject().Take(LocalHosting.MaxRegions).Where(entry => entry.Value.ValueKind == JsonValueKind.String)
                .Select(entry => Clean(entry.Name, 32) + ": " + Clean(entry.Value.GetString()!, 400)).ToList() : [];

    private static int? Port(JsonElement json) => Count(json, "port") is { } port and > 0 and < 65536 ? port : null;

    private static int? Count(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0 ? number : null;

    private static string? Text(JsonElement json, string name, int limit) =>
        LocalBot.Str(json, name) is { } text && Clean(text, limit) is { Length: > 0 } clean ? clean : null;

    private static string Clean(string text, int limit) {
        var clean = new StringBuilder();
        foreach (var c in text) if (c is '\n' or '\r' or '\t') clean.Append(' '); else if (!char.IsControl(c)) clean.Append(c);
        var kept = clean.ToString().Trim();
        return kept.Length > limit ? kept[..limit] : kept;
    }
}
