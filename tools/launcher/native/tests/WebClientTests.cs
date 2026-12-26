using Civ13.Launcher;

internal static class WebClientTests {
    public static int Run(string parentRoot) {
        var assertions = 0;
        void Require(bool condition, string message) {
            assertions++;
            if (!condition) throw new Exception("WebClientTests: " + message);
        }

        var root = Path.Combine(parentRoot, "web-client-tests");
        Directory.CreateDirectory(root);

        // Defaults and origin/hub helpers.
        var defaultSettings = WebClientConfig.Load(root);
        Require(defaultSettings.StartUrl == WebClientConfig.DefaultUrl, "missing config did not return default discord-app URL");
        Require(WebClientConfig.DefaultUrl == "https://discord-app.valzargaming.com/", "default URL does not point to discord-app.valzargaming.com");
        Require(WebClientConfig.UserDataFolder(root) == Path.Combine(root, "webview2"), "user data folder was not placed under launcher root");

        var defaultUri = new Uri(defaultSettings.StartUrl);
        Require(WebClientConfig.OriginOf(new Uri("https://discord-app.valzargaming.com/hotel/?mode=test")).AbsoluteUri == "https://discord-app.valzargaming.com/",
            "OriginOf did not strip path and query");
        Require(WebClientConfig.BuildHubUri(defaultUri).AbsoluteUri == "https://discord-app.valzargaming.com/?view=hub",
            "BuildHubUri did not produce All modes hub address");
        Require(WebClientConfig.BuildLiveUri(new Uri("https://discord-app.valzargaming.com/?view=hub")).AbsoluteUri == "https://discord-app.valzargaming.com/",
            "BuildLiveUri did not return root live view");

        // URL normalization: valid HTTPS and loopback HTTP.
        Require(WebClientConfig.TryNormalizeUrl("  https://DISCORD-APP.valzargaming.com:443/hotel/#frag ", out var normHttps, out _)
            && normHttps?.AbsoluteUri == "https://discord-app.valzargaming.com/hotel/",
            "HTTPS URL normalization failed to lowercase host, strip default port 443 and fragment");
        Require(WebClientConfig.TryNormalizeUrl("http://127.0.0.1:47302", out var normLoopback, out _)
            && normLoopback?.AbsoluteUri == "http://127.0.0.1:47302/",
            "loopback HTTP URL was rejected");
        Require(WebClientConfig.TryNormalizeUrl("http://localhost:47302/?view=hub", out var normLocalhost, out _)
            && normLocalhost?.AbsoluteUri == "http://localhost:47302/?view=hub",
            "localhost HTTP URL was rejected");
        Require(WebClientConfig.TryNormalizeUrl("http://[::1]:47302/", out var normIpv6Loopback, out _)
            && normIpv6Loopback?.AbsoluteUri == "http://[::1]:47302/",
            "IPv6 loopback HTTP URL was rejected");

        // Negative controls: invalid or unsafe URLs.
        foreach (var bad in new string?[] {
            null, "", "   ", "discord-app.valzargaming.com",
            "http://discord-app.valzargaming.com/",
            "http://example.com:47302/",
            "file:///C:/Windows/System32/cmd.exe",
            "javascript:alert(1)",
            "data:text/html,<script>alert(1)</script>",
            "https://user:pass@discord-app.valzargaming.com/",
            "https://discord-app.valzargaming.com/\r\nX-Injected: 1",
            "https://discord-app.valzargaming.com/with space",
            "byond://play.valzargaming.com:1714"
        }) {
            Require(!WebClientConfig.TryNormalizeUrl(bad, out _, out var err) && !string.IsNullOrEmpty(err),
                $"unsafe or invalid web client URL accepted: {bad ?? "<null>"}");
        }

        // Settings persistence round-trip and resilience.
        WebClientConfig.Save(root, new WebClientSettings("http://127.0.0.1:47302/"));
        Require(WebClientConfig.Load(root).StartUrl == "http://127.0.0.1:47302/", "saved loopback URL did not round-trip");
        Require(!Directory.EnumerateFiles(root, "web-client.json.*.tmp").Any(), "Save left temp files behind");

        File.WriteAllText(WebClientConfig.SettingsPath(root), "{not json");
        Require(WebClientConfig.Load(root).StartUrl == WebClientConfig.DefaultUrl, "corrupt web-client.json did not fall back to default");

        File.WriteAllText(WebClientConfig.SettingsPath(root), """{"schema":99,"url":"https://other.example/"}""");
        Require(WebClientConfig.Load(root).StartUrl == WebClientConfig.DefaultUrl, "unknown schema did not fall back to default");

        File.WriteAllText(WebClientConfig.SettingsPath(root), """{"schema":1,"url":"file:///C:/evil.html"}""");
        Require(WebClientConfig.Load(root).StartUrl == WebClientConfig.DefaultUrl, "unsafe persisted URL did not fall back to default");

        var rejectedSave = false;
        try { WebClientConfig.Save(root, new WebClientSettings("http://remote.example/")); }
        catch (InvalidDataException) { rejectedSave = true; }
        Require(rejectedSave, "Save accepted non-loopback HTTP URL");

        WebClientConfig.Reset(root);
        Require(!File.Exists(WebClientConfig.SettingsPath(root)), "Reset did not remove settings file");
        WebClientConfig.Reset(root); // idempotent

        // Local host discovery from group.json -> discord_activity.config.
        var hostDir = Path.Combine(root, "host-discovery");
        Directory.CreateDirectory(hostDir);
        var activityConfig = Path.Combine(hostDir, "discord-activity.json");
        var groupConfig = Path.Combine(hostDir, "earth.json");
        File.WriteAllText(activityConfig, """{"port":47315}""");
        File.WriteAllText(groupConfig, System.Text.Json.JsonSerializer.Serialize(new { discord_activity = new { config = activityConfig } }));
        Require(WebClientConfig.TryDiscoverLocalUrl(groupConfig)?.AbsoluteUri == "http://127.0.0.1:47315/",
            "TryDiscoverLocalUrl did not read configured port");

        File.WriteAllText(activityConfig, """{}""");
        Require(WebClientConfig.TryDiscoverLocalUrl(groupConfig)?.AbsoluteUri == "http://127.0.0.1:47302/",
            "TryDiscoverLocalUrl did not fall back to default port 47302");

        File.WriteAllText(activityConfig, """{"port":99999}""");
        Require(WebClientConfig.TryDiscoverLocalUrl(groupConfig) == null,
            "TryDiscoverLocalUrl accepted out-of-range port");
        Require(WebClientConfig.TryDiscoverLocalUrl(Path.Combine(hostDir, "missing.json")) == null,
            "TryDiscoverLocalUrl did not ignore missing group config");

        // Navigation policy decisions.
        var origin = new Uri(WebClientConfig.DefaultUrl);
        Require(WebClientNavigation.Decide(new Uri("https://discord-app.valzargaming.com/"), origin) == WebClientNavigationAction.AllowInApp,
            "app root navigation was not allowed in-app");
        Require(WebClientNavigation.Decide(new Uri("https://discord-app.valzargaming.com/hotel/"), origin, isNewWindow: true) == WebClientNavigationAction.AllowInApp,
            "same-origin new window was not routed in-app");
        Require(WebClientNavigation.Decide(new Uri("https://discord.com/oauth2/authorize?client_id=1562126764849897544"), origin) == WebClientNavigationAction.AllowInApp,
            "Discord OAuth authorize page was not allowed in-app");
        Require(WebClientNavigation.Decide(new Uri("https://ptb.discord.com/login"), origin) == WebClientNavigationAction.AllowInApp,
            "Discord subdomain was not allowed in-app");
        Require(WebClientNavigation.Decide(new Uri("https://challenges.cloudflare.com/cdn-cgi/challenge"), origin) == WebClientNavigationAction.AllowInApp,
            "Cloudflare challenge host was not allowed in-app");
        Require(WebClientNavigation.Decide(new Uri("https://notdiscord.com/phish"), origin) == WebClientNavigationAction.OpenExternalBrowser,
            "lookalike domain matched Discord auth allowlist");
        Require(WebClientNavigation.Decide(new Uri("https://www.byond.com/members/example"), origin, isNewWindow: true) == WebClientNavigationAction.OpenExternalBrowser,
            "byond.com external link was not routed to external browser");
        Require(WebClientNavigation.Decide(new Uri("byond://play.valzargaming.com:1714"), origin) == WebClientNavigationAction.OpenByond,
            "valid byond:// link was not routed to OpenByond");
        Require(WebClientNavigation.Decide(new Uri("byond://play.valzargaming.com"), origin) == WebClientNavigationAction.Block,
            "portless byond:// link was not blocked");
        Require(WebClientNavigation.Decide(new Uri("about:blank"), origin, isNewWindow: false) == WebClientNavigationAction.AllowInApp,
            "about:blank frame was blocked");
        Require(WebClientNavigation.Decide(new Uri("about:blank"), origin, isNewWindow: true) == WebClientNavigationAction.Block,
            "about:blank new window was not blocked");
        Require(WebClientNavigation.Decide(new Uri("blob:https://discord-app.valzargaming.com/123"), origin, isNewWindow: false) == WebClientNavigationAction.AllowInApp,
            "blob frame was blocked");
        foreach (var blocked in new[] {
            "file:///C:/Windows/win.ini",
            "edge://settings",
            "javascript:alert(1)",
            "http://example.com/",
            "https://user:pass@discord-app.valzargaming.com/",
            "byond://play.valzargaming.com:1714/?evil=1"
        }) {
            Require(WebClientNavigation.Decide(new Uri(blocked), origin) == WebClientNavigationAction.Block,
                "blocked URI was allowed: " + blocked);
        }

        // BYOND URI parsing and host policy.
        Require(WebClientNavigation.TryParseByondUri(new Uri("byond://Play.ValZarGaming.com:1725"), out var byondTarget)
            && byondTarget?.Host == "play.valzargaming.com" && byondTarget.Port == 1725,
            "valid byond:// URI did not parse cleanly");
        Require(!WebClientNavigation.TryParseByondUri(new Uri("byond://play.valzargaming.com:1725/extra"), out _),
            "byond:// URI with path was accepted");
        Require(!WebClientNavigation.TryParseByondUri(new Uri("byond://user@play.valzargaming.com:1725"), out _),
            "byond:// URI with userinfo was accepted");
        Require(WebClientNavigation.IsAllowedByondHost("play.valzargaming.com", origin), "approved host play.valzargaming.com was refused");
        Require(WebClientNavigation.IsAllowedByondHost("civ13.com", origin), "approved host civ13.com was refused");
        Require(!WebClientNavigation.IsAllowedByondHost("evil.example", origin), "unapproved host was allowed");
        Require(!WebClientNavigation.IsAllowedByondHost("127.0.0.1", origin), "loopback BYOND host was allowed from remote origin");
        Require(WebClientNavigation.IsAllowedByondHost("127.0.0.1", new Uri("http://127.0.0.1:47302/")),
            "loopback BYOND host was refused from loopback web client");

        // PrepareByondLaunch safety.
        var req = Civ13.Launcher.Program.RequiredByond();
        var launch = WebClientNavigation.PrepareByondLaunch(@"C:\byond\bin", req, _ => true, "72.218.249.221", 1725);
        Require(!launch.UseShellExecute && launch.FileName == Path.Combine(@"C:\byond\bin", "dreamseeker.exe")
            && launch.ArgumentList.SequenceEqual(["byond://72.218.249.221:1725"]),
            "PrepareByondLaunch did not build direct IPv4 Dream Seeker command");

        var rejectedIp = false;
        try { WebClientNavigation.PrepareByondLaunch(@"C:\byond\bin", req, _ => true, "play.valzargaming.com", 1725); }
        catch (IOException) { rejectedIp = true; }
        Require(rejectedIp, "PrepareByondLaunch accepted non-IPv4 hostname instead of verified IP literal");

        return assertions;
    }
}
