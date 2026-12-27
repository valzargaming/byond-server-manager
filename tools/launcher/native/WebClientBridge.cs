using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Civ13.Launcher;

// Strict, bounded message bridge between the embedded Web client (discord-app.valzargaming.com)
// and the launcher's Discord Social SDK presence and civ13-voice.exe systems.
// Plain net8.0 with no WinForms or WebView2 types so every offline test suite can verify it.
public sealed record WebClientActivityState(
    string Tab,
    string? GameId,
    string? GameName,
    string? Land,
    bool Playing,
    string? JoinUrl);

public sealed record WebClientVoiceState(
    bool Attached,
    string? Host,
    int? Port,
    string? Error);

public abstract record WebClientBridgeMessage;
public sealed record WebClientStateMessage(WebClientActivityState State) : WebClientBridgeMessage;
public sealed record WebClientVoiceMessage(WebClientVoiceState Voice) : WebClientBridgeMessage;

public static class WebClientBridge {
    public const int ProtocolVersion = 1;
    public const int MaxMessageBytes = 8192;

    private static readonly Regex SafeId = new("^[a-z0-9_-]{1,32}$", RegexOptions.Compiled);

    public static WebClientBridgeMessage? Parse(string? rawJson) {
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson.Length > MaxMessageBytes) return null;
        try {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                return null;
            var type = typeProp.GetString();
            return type switch {
                "state" => ParseState(root),
                "voice_state" => ParseVoiceState(root),
                _ => null
            };
        } catch (JsonException) {
            return null;
        }
    }

    private static WebClientStateMessage? ParseState(JsonElement root) {
        var tab = CleanString(root, "tab", 16)?.ToLowerInvariant();
        if (tab is not ("hub" or "live" or "plan" or "page")) return null;
        var gameId = CleanId(root, "gameId");
        var gameName = CleanString(root, "gameName", 64);
        var land = CleanId(root, "land");
        var playing = root.TryGetProperty("playing", out var p) && p.ValueKind == JsonValueKind.True;
        var joinUrl = CleanJoinUrl(root, "joinUrl");
        return new WebClientStateMessage(new WebClientActivityState(tab, gameId, gameName, land, playing, joinUrl));
    }

    private static WebClientVoiceMessage? ParseVoiceState(JsonElement root) {
        var attached = root.TryGetProperty("attached", out var a) && a.ValueKind == JsonValueKind.True;
        var host = CleanString(root, "host", 253)?.ToLowerInvariant();
        int? port = null;
        if (root.TryGetProperty("port", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var portNum) && portNum is >= 1 and <= 65535)
            port = portNum;
        if (attached && (string.IsNullOrEmpty(host) || port == null)) return null;
        var error = CleanString(root, "error", 200);
        return new WebClientVoiceMessage(new WebClientVoiceState(attached, host, port, error));
    }

    private static string? CleanId(JsonElement root, string name) {
        var raw = CleanString(root, name, 32)?.ToLowerInvariant();
        return raw != null && SafeId.IsMatch(raw) ? raw : null;
    }

    private static string? CleanJoinUrl(JsonElement root, string name) {
        var raw = CleanString(root, name, 256);
        if (raw == null) return null;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && WebClientNavigation.TryParseByondUri(uri, out var target) && target != null
            ? $"byond://{target.Host}:{target.Port.ToString(CultureInfo.InvariantCulture)}"
            : null;
    }

    private static string? CleanString(JsonElement root, string name, int maxLength) {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String) return null;
        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = new string(raw.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    public static string HelloJson(bool presenceAvailable, bool voiceAvailable) =>
        JsonSerializer.Serialize(new {
            type = "launcher_hello",
            v = ProtocolVersion,
            presence = presenceAvailable,
            voice = voiceAvailable
        });

    public static string VoiceAttachJson(string voiceKey, bool ageConfirmed) {
        if (!ageConfirmed)
            throw new InvalidOperationException("Cannot attach voice chat before Discord minimum age is confirmed.");
        if (!VoiceChat.ValidKey(voiceKey))
            throw new ArgumentException("Voice key is malformed.", nameof(voiceKey));
        return JsonSerializer.Serialize(new {
            type = "voice_attach",
            v = ProtocolVersion,
            key = voiceKey,
            age = 1
        });
    }

    public static string VoiceDetachJson() =>
        JsonSerializer.Serialize(new {
            type = "voice_detach",
            v = ProtocolVersion
        });
}

public static class WebClientPresence {
    public static WebClientActivityState? FromUrl(Uri? current, Uri appOrigin) {
        ArgumentNullException.ThrowIfNull(appOrigin);
        if (current == null || !current.IsAbsoluteUri || !WebClientNavigation.SameOrigin(current, appOrigin))
            return null;
        var path = current.AbsolutePath;
        if (path.Equals("/hotel", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/hotel/", StringComparison.OrdinalIgnoreCase)) {
            return new WebClientActivityState("page", "hotel", "Hotel Delphine", "hotel", Playing: true, JoinUrl: null);
        }
        var query = current.Query;
        if (query.Contains("view=hub", StringComparison.OrdinalIgnoreCase)) {
            return new WebClientActivityState("hub", null, null, null, Playing: false, JoinUrl: null);
        }
        return new WebClientActivityState("live", "civ13", "Civ13", null, Playing: false, JoinUrl: null);
    }

    // Matches a mode's public join_url (e.g. byond://play.valzargaming.com:1714) to an approved
    // ServerCatalog GameTarget so the Social SDK companion can offer a safe Join party secret.
    public static GameTarget? CatalogTarget(string? joinUrl) {
        if (string.IsNullOrWhiteSpace(joinUrl) || !Uri.TryCreate(joinUrl, UriKind.Absolute, out var uri))
            return null;
        if (!WebClientNavigation.TryParseByondUri(uri, out var target) || target == null)
            return null;
        var provider = target.Host switch {
            ServerCatalog.OfficialHost => "Civ13.com",
            Connection.Host => "ValZarGaming",
            _ => null
        };
        if (provider == null) return null;
        return ServerCatalog.Candidates(provider).FirstOrDefault(candidate => candidate.Port == target.Port);
    }

    // Produces safe, bounded Rich Presence text (never character names, ckeys, coordinates or secrets).
    public static (string Details, string State, GameTarget? JoinTarget) Describe(WebClientActivityState state) {
        ArgumentNullException.ThrowIfNull(state);
        var game = string.IsNullOrWhiteSpace(state.GameName) ? "Civ13" : state.GameName.Trim();
        var region = FormatLand(state.Land);
        return state.Tab switch {
            "hub" => ("In the launcher", "Browsing game modes", null),
            "plan" => ($"Planning in {game}", "Web client", null),
            "page" => ($"Playing {game}", "Web client", null),
            _ when state.Playing => (
                $"Playing {game}",
                region != null ? $"Region: {region} - Web client" : "Web client",
                CatalogTarget(state.JoinUrl)),
            _ => (
                $"Watching {game}",
                region != null ? $"Region: {region} - Web client" : "Web client",
                null)
        };
    }

    public static Uri TargetUrlForJoin(Uri appOrigin, GameTarget target) {
        ArgumentNullException.ThrowIfNull(appOrigin);
        ArgumentNullException.ThrowIfNull(target);
        // Primary ValZarGaming gate opens straight to live view; other targets open the All modes hub.
        if (target.Provider == "ValZarGaming" && target.Port == ServerCatalog.GatePort("ValZarGaming"))
            return WebClientConfig.BuildLiveUri(appOrigin);
        return WebClientConfig.BuildHubUri(appOrigin);
    }

    private static string? FormatLand(string? land) {
        if (string.IsNullOrWhiteSpace(land)) return null;
        var words = land.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return null;
        var formatted = words.Select(w => char.ToUpper(w[0], CultureInfo.InvariantCulture) + (w.Length > 1 ? w[1..] : ""));
        return string.Join(' ', formatted);
    }
}
