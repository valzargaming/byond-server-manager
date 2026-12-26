using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Civ13.Launcher;

// Settings and security policy for the built-in web client (https://discord-app.valzargaming.com).
// Plain net8.0 with no WinForms or WebView2 types so every offline test project can verify it.
public sealed record WebClientSettings(string StartUrl) {
    public static WebClientSettings Default => new(WebClientConfig.DefaultUrl);
}

public static class WebClientConfig {
    public const int CurrentSchema = 1;
    public const string DefaultUrl = "https://discord-app.valzargaming.com/";
    public const string RuntimeDownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
    public const string FileName = "web-client.json";
    public const string UserDataFolderName = "webview2";
    private const int MaxUrlLength = 2048;
    private const int DefaultLocalPort = 47302;

    public static string SettingsPath(string root) => Path.Combine(root, FileName);
    public static string UserDataFolder(string root) => Path.Combine(root, UserDataFolderName);

    public static bool IsLoopbackHost(string? host) {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var clean = host.Trim();
        if (clean.StartsWith('[') && clean.EndsWith(']')) clean = clean[1..^1];
        if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(clean, out var address) && IPAddress.IsLoopback(address);
    }

    // Allows HTTPS origins and loopback HTTP (for a local discord_activity host), rejecting credentials,
    // fragments, control characters, and non-loopback plain HTTP.
    public static bool TryNormalizeUrl(string? input, out Uri? normalized, out string? error) {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(input)) {
            error = "Enter an https:// address (or a local http://127.0.0.1 address).";
            return false;
        }
        var trimmed = input.Trim();
        if (trimmed.Length > MaxUrlLength) {
            error = "The web client address is too long.";
            return false;
        }
        if (trimmed.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch))) {
            error = "The web client address cannot contain spaces or control characters.";
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) {
            error = "Enter a valid absolute URL such as https://discord-app.valzargaming.com/.";
            return false;
        }
        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !isHttp) {
            error = "Only https:// addresses (or local http://127.0.0.1 addresses) are allowed.";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo)) {
            error = "Embedded credentials in the web client address are not allowed.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(uri.Host)) {
            error = "The web client address must include a host name.";
            return false;
        }
        if (isHttp && !IsLoopbackHost(uri.Host)) {
            error = "Plain http:// is only allowed for localhost or 127.0.0.1; use https:// for remote hosts.";
            return false;
        }
        if (uri.Port is <= 0 or > 65535) {
            error = "The web client address has an invalid port.";
            return false;
        }
        var builder = new UriBuilder(uri) {
            Scheme = isHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
            Host = uri.Host.ToLowerInvariant(),
            Path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath,
            Fragment = ""
        };
        if ((isHttps && uri.Port == 443) || (isHttp && uri.Port == 80)) builder.Port = -1;
        normalized = builder.Uri;
        return true;
    }

    public static Uri OriginOf(Uri uri) {
        ArgumentNullException.ThrowIfNull(uri);
        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var builder = new UriBuilder(uri.Scheme.ToLowerInvariant(), uri.Host.ToLowerInvariant()) {
            Port = (isHttps && uri.Port == 443) || (!isHttps && uri.Port == 80) ? -1 : uri.Port,
            Path = "/"
        };
        return builder.Uri;
    }

    public static Uri BuildLiveUri(Uri startUri) => OriginOf(startUri);

    public static Uri BuildHubUri(Uri startUri) {
        var origin = OriginOf(startUri);
        return new Uri(origin, "/?view=hub");
    }

    public static WebClientSettings Load(string root) {
        try {
            var path = SettingsPath(root);
            if (!File.Exists(path)) return WebClientSettings.Default;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return WebClientSettings.Default;
            if (!document.RootElement.TryGetProperty("schema", out var schema)
                || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out var version)
                || version != CurrentSchema)
                return WebClientSettings.Default;
            if (!document.RootElement.TryGetProperty("url", out var urlElement)
                || urlElement.ValueKind != JsonValueKind.String)
                return WebClientSettings.Default;
            return TryNormalizeUrl(urlElement.GetString(), out var normalized, out _)
                ? new WebClientSettings(normalized!.AbsoluteUri)
                : WebClientSettings.Default;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) {
            return WebClientSettings.Default;
        }
    }

    public static void Save(string root, WebClientSettings settings) {
        ArgumentNullException.ThrowIfNull(settings);
        if (!TryNormalizeUrl(settings.StartUrl, out var normalized, out var error))
            throw new InvalidDataException(error ?? "Invalid web client URL.");
        Directory.CreateDirectory(root);
        var path = SettingsPath(root);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var payload = JsonSerializer.Serialize(new { schema = CurrentSchema, url = normalized!.AbsoluteUri },
            new JsonSerializerOptions { WriteIndented = true });
        try {
            File.WriteAllText(temp, payload + Environment.NewLine);
            File.Move(temp, path, true);
        } finally {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static void Reset(string root) {
        var path = SettingsPath(root);
        if (File.Exists(path)) File.Delete(path);
    }

    // Read-only convenience for hosts that also run tools/discord_activity on this PC:
    // discovers http://127.0.0.1:<port>/ from group.json -> discord_activity.config without touching host.json.
    public static Uri? TryDiscoverLocalUrl(string? groupConfigPath) {
        if (string.IsNullOrWhiteSpace(groupConfigPath) || !File.Exists(groupConfigPath)) return null;
        try {
            using var groupDoc = JsonDocument.Parse(File.ReadAllText(groupConfigPath));
            if (groupDoc.RootElement.ValueKind != JsonValueKind.Object
                || !groupDoc.RootElement.TryGetProperty("discord_activity", out var activity)
                || activity.ValueKind != JsonValueKind.Object
                || !activity.TryGetProperty("config", out var configProp)
                || configProp.ValueKind != JsonValueKind.String)
                return null;
            var configPath = configProp.GetString();
            if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath)) return null;
            using var cfgDoc = JsonDocument.Parse(File.ReadAllText(configPath));
            if (cfgDoc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var port = DefaultLocalPort;
            if (cfgDoc.RootElement.TryGetProperty("port", out var portProp)
                && portProp.ValueKind == JsonValueKind.Number
                && portProp.TryGetInt32(out var configuredPort)) {
                if (configuredPort is < 1 or > 65535) return null;
                port = configuredPort;
            }
            return new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or UriFormatException) {
            return null;
        }
    }
}

public enum WebClientNavigationAction {
    AllowInApp,
    OpenExternalBrowser,
    OpenByond,
    Block
}

public sealed record ByondLinkTarget(string Host, int Port);

public static class WebClientNavigation {
    private static readonly Regex SafeHostPattern = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$", RegexOptions.Compiled);

    private static readonly string[] DiscordAuthDomains = [
        "discord.com",
        "discordapp.com",
        "hcaptcha.com",
        "challenges.cloudflare.com"
    ];

    public static bool SameOrigin(Uri a, Uri b) {
        if (!string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)) return false;
        return a.Port == b.Port;
    }

    public static bool IsDiscordAuthHost(string? host) {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var clean = host.Trim().TrimEnd('.').ToLowerInvariant();
        foreach (var domain in DiscordAuthDomains) {
            if (clean == domain || clean.EndsWith("." + domain, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool TryParseByondUri(Uri? uri, out ByondLinkTarget? target) {
        target = null;
        if (uri == null || !uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, "byond", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (uri.AbsolutePath is not ("" or "/")) return false;
        if (uri.IsDefaultPort || uri.Port is < 1 or > 65535) return false;
        var host = uri.Host.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || host.Length > 253) return false;
        if (IPAddress.TryParse(host, out var ip)) {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        } else if (!SafeHostPattern.IsMatch(host)) {
            return false;
        }
        target = new ByondLinkTarget(host, uri.Port);
        return true;
    }

    public static bool IsAllowedByondHost(string host, Uri appOrigin) {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var normalized = host.Trim().ToLowerInvariant();
        if (Connection.IsApprovedHost(normalized)) return true;
        return WebClientConfig.IsLoopbackHost(appOrigin.Host) && WebClientConfig.IsLoopbackHost(normalized);
    }

    public static WebClientNavigationAction Decide(Uri? target, Uri appOrigin, bool isNewWindow = false) {
        ArgumentNullException.ThrowIfNull(appOrigin);
        if (target == null || !target.IsAbsoluteUri) return WebClientNavigationAction.Block;

        var scheme = target.Scheme.ToLowerInvariant();
        if (!isNewWindow && (scheme is "blob" or "data"
                || (scheme == "about" && target.AbsoluteUri is "about:blank" or "about:srcdoc"))) {
            return WebClientNavigationAction.AllowInApp;
        }

        if (scheme == "byond")
            return TryParseByondUri(target, out _) ? WebClientNavigationAction.OpenByond : WebClientNavigationAction.Block;

        if (!string.IsNullOrEmpty(target.UserInfo)) return WebClientNavigationAction.Block;

        if (scheme is "https" or "http" && SameOrigin(target, appOrigin))
            return WebClientNavigationAction.AllowInApp;

        if (scheme == "https" && IsDiscordAuthHost(target.Host))
            return WebClientNavigationAction.AllowInApp;

        if (scheme == "https" && !string.IsNullOrWhiteSpace(target.Host))
            return WebClientNavigationAction.OpenExternalBrowser;

        return WebClientNavigationAction.Block;
    }

    // Builds a direct Dream Seeker launch command using a verified IPv4 literal (no shell execution).
    public static ProcessStartInfo PrepareByondLaunch(string byondBin, ByondRequirement requirement,
        Func<string, bool> matchesClient, string resolvedIp, int port) {
        ArgumentNullException.ThrowIfNull(requirement);
        ArgumentNullException.ThrowIfNull(matchesClient);
        requirement.Validate();
        if (!matchesClient(byondBin))
            throw new IOException("Required BYOND " + requirement.Version + " client unavailable.");
        if (!IPAddress.TryParse(resolvedIp, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            throw new IOException("Invalid resolved IPv4 game address.");
        if (port is < 1 or > 65535)
            throw new IOException("Invalid game port.");
        var start = new ProcessStartInfo(Path.Combine(byondBin, "dreamseeker.exe")) {
            UseShellExecute = false,
            WorkingDirectory = byondBin
        };
        start.ArgumentList.Add($"byond://{ip}:{port.ToString(CultureInfo.InvariantCulture)}");
        return start;
    }
}
