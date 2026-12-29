using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Civ13.Launcher.WebPanel;

// Live operator map view: streams incremental appearance/tile deltas from the world's
// "panel_watch" action (observe scope, no HUD) and attaches sliced RGBA sprites from
// the local game checkout (PanelDmi / PanelSpriteCache). Whole icon files never leave the PC.
public sealed partial class PanelOperator {
    public const int WatchFramesPerMinute = 900;
    public const int MaxWatchSessions = 8;
    public static readonly TimeSpan WatchIdle = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan WatchBusyWait = TimeSpan.FromSeconds(5);

    private readonly PanelSpriteCache spriteCache = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> watchFrames = [];
    private readonly Dictionary<string, WatchSession> watchSessions = [];

    private sealed class WatchSession(string id, string deviceId, string regionId, DateTimeOffset used) {
        public string Id { get; } = id;
        public string DeviceId { get; } = deviceId;
        public string RegionId { get; } = regionId;
        public DateTimeOffset LastUsed { get; set; } = used;
        public int WorldWatchId { get; set; }
        public List<PanelDmi?> Icons { get; } = [];
        public HashSet<(int Icon, string State)> SentSprites { get; } = [];
        public SemaphoreSlim Busy { get; } = new(1, 1);
    }

    public async Task<PanelResponse> WatchFrame(PanelDevice device, JsonObject body) {
        if (!device.Operator) return PanelResponse.Error(403, "This phone does not have the operator page. Turn it on in the launcher on the PC.");
        if (Text(body, "region", 32) is not { } regionId || Regions().FirstOrDefault(r => r.Id == regionId) is not { Port: > 0 } region)
            return PanelResponse.Error(404, "No such region.");
        if (body.Any(pair => pair.Key is not ("action" or "region" or "target" or "radius" or "watch"))
                || Text(body, "target", 40) is not { } target || !TargetPattern().IsMatch(target))
            return PanelResponse.Error(400, "Send a player, an object or a tile to watch.");
        var radius = ViewRadius;
        if (body["radius"] is not null && (body["radius"] is not JsonValue given || !given.TryGetValue<int>(out radius) || radius is < 1 or > ViewRadius))
            return PanelResponse.Error(400, "The radius must be from 1 to " + ViewRadius + " tiles.");
        string? watchId = null;
        if (body["watch"] is not null) {
            if (Text(body, "watch", 32) is not { Length: 32 } wid || !wid.All(char.IsAsciiHexDigitLower))
                return PanelResponse.Error(400, "Send a valid watch id.");
            watchId = wid;
        }
        if (Halted(regionId) is { } stopped) return PanelResponse.Error(409, stopped);
        if (!Allow(watchFrames, device.Id, WatchFramesPerMinute)) return PanelResponse.Error(429, "Too many live view requests from this phone. Wait a moment.");

        WatchSession session;
        lock (gate) {
            PruneWatches();
            if (watchId != null && watchSessions.TryGetValue(watchId, out var existing)
                    && existing.DeviceId == device.Id && existing.RegionId == regionId) {
                session = existing;
                session.LastUsed = now();
            } else {
                // One active watch per device: drop any older session belonging to this device.
                foreach (var old in watchSessions.Values.Where(s => s.DeviceId == device.Id).Select(s => s.Id).ToList())
                    watchSessions.Remove(old);
                if (watchSessions.Count >= MaxWatchSessions)
                    return PanelResponse.Error(503, "Too many live views are open right now. Try again in a moment.");
                session = new WatchSession(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), device.Id, regionId, now());
                watchSessions[session.Id] = session;
            }
        }

        if (!await session.Busy.WaitAsync(WatchBusyWait))
            return PanelResponse.Json(200, new JsonObject { ["watch"] = session.Id, ["region"] = regionId, ["same"] = true });

        try {
            if (Halted(regionId) is { } haltedNow) return PanelResponse.Error(409, haltedNow);
            session.LastUsed = now();
            var (error, first) = await AskWatch(device, region, session, target, radius);
            if (error != null) return error;
            if (first is not JsonObject head) return PanelResponse.Error(502, "The world's live view answer was not readable.");
            if (head["watch"] is JsonValue widVal && widVal.TryGetValue<int>(out var worldWatch) && worldWatch > 0)
                session.WorldWatchId = worldWatch;
            if (head["same"] is JsonValue sameVal && ((sameVal.TryGetValue<bool>(out var sb) && sb) || (sameVal.TryGetValue<int>(out var si) && si != 0)))
                return PanelResponse.Json(200, new JsonObject { ["watch"] = session.Id, ["region"] = regionId, ["same"] = true });

            if (WatchPart(head, 1) is not { } opened)
                return PanelResponse.Error(502, "The world's live view frame was not readable.");
            var (wId, frameNum, parts, text) = opened;
            session.WorldWatchId = wId;

            var dump = new StringBuilder(text);
            for (var part = 2; part <= parts; part++) {
                var (failed, next) = await Ask(device, region, "panel_watch", new JsonObject {
                    ["watch"] = wId, ["frame"] = frameNum, ["part"] = part,
                }, swift: true);
                if (failed != null) return failed;
                if (WatchPart(next, part) is not { } more || more.Watch != wId || more.Frame != frameNum || more.Parts != parts)
                    return PanelResponse.Error(502, "The world's live view frame was not readable.");
                dump.Append(more.Text);
            }

            JsonObject frame;
            try {
                if (JsonNode.Parse(dump.ToString()) is not JsonObject parsed)
                    return PanelResponse.Error(502, "The world's live view frame was not readable.");
                frame = parsed;
            } catch (JsonException) {
                return PanelResponse.Error(502, "The world's live view frame was not readable.");
            }

            var isReset = frame["reset"] is JsonValue rv && ((rv.TryGetValue<int>(out var ri) && ri != 0) || (rv.TryGetValue<bool>(out var rb) && rb));
            if (isReset) {
                session.Icons.Clear();
                session.SentSprites.Clear();
            }

            var gameDir = GameDirectoryFor(regionId);
            if (frame["icons"] is JsonArray iconRows) {
                foreach (var node in iconRows)
                    session.Icons.Add(spriteCache.Load(gameDir, node as JsonObject));
            }
            frame.Remove("icons");

            var sprites = new JsonArray();
            if (frame["appearances"] is JsonArray apps) {
                foreach (var node in apps) {
                    if (node is not JsonObject app) continue;
                    if (app["icon"] is not JsonValue iv || !iv.TryGetValue<int>(out var iconNum) || iconNum < 1 || iconNum > session.Icons.Count) continue;
                    var stateName = app["icon_state"] is JsonValue sv && sv.TryGetValue<string>(out var st) ? st : "";
                    if (!session.SentSprites.Add((iconNum, stateName))) continue;
                    var dmi = session.Icons[iconNum - 1];
                    if (dmi?.SpriteOf(iconNum, stateName) is { } sprite) sprites.Add(sprite);
                }
            }
            frame["sprites"] = sprites;
            frame["number"] = frameNum;

            return PanelResponse.Json(200, new JsonObject {
                ["watch"] = session.Id,
                ["region"] = regionId,
                ["frame"] = frame,
            });
        } finally {
            session.Busy.Release();
        }
    }

    public PanelResponse WatchStop(PanelDevice device, JsonObject body) {
        if (!device.Operator) return PanelResponse.Error(403, "This phone does not have the operator page. Turn it on in the launcher on the PC.");
        if (body.Any(pair => pair.Key is not ("action" or "watch")))
            return PanelResponse.Error(400, "Invalid watch-stop request.");
        lock (gate) {
            foreach (var old in watchSessions.Values.Where(s => s.DeviceId == device.Id).Select(s => s.Id).ToList())
                watchSessions.Remove(old);
        }
        return PanelResponse.Json(200, new JsonObject { ["stopped"] = true });
    }

    private async Task<(PanelResponse? Error, JsonNode? Result)> AskWatch(PanelDevice device, (string Id, string Name, int Port) region, WatchSession session, string target, int radius) {
        var args = new JsonObject { ["target"] = target, ["radius"] = radius };
        if (session.WorldWatchId > 0) args["watch"] = session.WorldWatchId;
        var (error, result) = await Ask(device, region, "panel_watch", args, swift: true);
        if (error != null && session.WorldWatchId > 0 && Message(error).Contains("ended", StringComparison.OrdinalIgnoreCase)) {
            session.WorldWatchId = 0;
            session.Icons.Clear();
            session.SentSprites.Clear();
            return await Ask(device, region, "panel_watch", new JsonObject { ["target"] = target, ["radius"] = radius }, swift: true);
        }
        return (error, result);
    }

    private string GameDirectoryFor(string regionId) {
        if (RegionEntries().FirstOrDefault(r => r.Id == regionId) is { GameDirectory.Length: > 0 } entry)
            return entry.GameDirectory;
        if (host.Games is { Count: > 0 } games) {
            var match = games.FirstOrDefault(g => string.Equals(g.Id, regionId, StringComparison.OrdinalIgnoreCase));
            if (match is { GameDirectory.Length: > 0 }) return match.GameDirectory;
        }
        return host.GameDirectory;
    }

    private void PruneWatches() {
        var cutoff = now() - WatchIdle;
        foreach (var stale in watchSessions.Values.Where(s => s.LastUsed < cutoff).Select(s => s.Id).ToList())
            watchSessions.Remove(stale);
    }

    private static (int Watch, int Frame, int Parts, string Text)? WatchPart(JsonNode? result, int part) {
        if (result is not JsonObject json
                || json["watch"] is not JsonValue w || !w.TryGetValue<int>(out var watch) || watch < 1
                || json["frame"] is not JsonValue f || !f.TryGetValue<int>(out var frame) || frame < 1
                || json["parts"] is not JsonValue p || !p.TryGetValue<int>(out var parts) || parts is < 1 or > MaxViewParts
                || json["part"] is not JsonValue n || !n.TryGetValue<int>(out var number) || number != part
                || json["text"] is not JsonValue t || !t.TryGetValue<string>(out var text))
            return null;
        return (watch, frame, parts, text);
    }
}
