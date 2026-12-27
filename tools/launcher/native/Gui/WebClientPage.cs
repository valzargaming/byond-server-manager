using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Civ13.Launcher.Gui;

// Built-in WebView2 tab hosting the Civ13 web interface (https://discord-app.valzargaming.com/).
// Lazily initializes Chromium/WebView2 on first visit so hosts that only use management tabs
// pay zero browser overhead and offline --render-tabs never touches the network.
internal sealed partial class LauncherWindow {
    private static bool webView2LoaderConfigured;

    private TabPage? webClientPage;
    private WebView2? webClientView;
    private Panel? webClientViewport;
    private TableLayoutPanel? webClientOverlay;
    private CardPanel? webClientNoticeCard;
    private Label? webClientUrlLabel, webClientNoticeTitle, webClientNoticeBody;
    private Button? webClientBackBtn, webClientForwardBtn, webClientReloadBtn, webClientHubBtn, webClientLiveBtn;
    private Button? webClientAddressBtn, webClientBrowserBtn;
    private Button? webClientActionBtn, webClientDownloadBtn, webClientFallbackBrowserBtn;

    private WebClientSettings webClientSettings = WebClientSettings.Default;
    private Uri webClientOrigin = new(WebClientConfig.DefaultUrl);
    private Uri webClientCurrentUri = new(WebClientConfig.DefaultUrl);
    private Uri? webClientPendingUri;
    private bool webClientInitializing, webClientReady, webClientDisposed;
    private bool startOnWebClient;
    private WebClientActivityState? webClientState;
    private DateTimeOffset webClientStateSince = DateTimeOffset.UtcNow;
    private bool webClientBridgeSeen;
    private string? webClientVoiceKey;
    private string? webClientVoiceLand;
    private bool webClientVoiceActive;
    private VoiceSession? webClientVoiceSession;

    private void ConfigureWebView2LoaderPath() {
        if (webView2LoaderConfigured) return;
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("webview2/WebView2Loader.dll");
        if (stream != null) {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var dir = Path.Combine(WebClientConfig.UserDataFolder(root), "loader", hash[..12]);
            var dllPath = Path.Combine(dir, "WebView2Loader.dll");
            Directory.CreateDirectory(dir);
            if (!File.Exists(dllPath) || new FileInfo(dllPath).Length != bytes.Length) {
                var temp = dllPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try {
                    File.WriteAllBytes(temp, bytes);
                    File.Move(temp, dllPath, true);
                } finally {
                    if (File.Exists(temp)) File.Delete(temp);
                }
            }
            CoreWebView2Environment.SetLoaderDllFolderPath(dir);
            webView2LoaderConfigured = true;
            return;
        }
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string raw) {
            foreach (var dir in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
                try {
                    if (File.Exists(Path.Combine(dir, "WebView2Loader.dll"))) {
                        CoreWebView2Environment.SetLoaderDllFolderPath(dir);
                        webView2LoaderConfigured = true;
                        return;
                    }
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }
        webView2LoaderConfigured = true;
    }

    private TabPage BuildWebClientPage() {
        webClientSettings = WebClientConfig.Load(root);
        webClientCurrentUri = new Uri(webClientSettings.StartUrl);
        webClientOrigin = WebClientConfig.OriginOf(webClientCurrentUri);

        var page = webClientPage = new TabPage("Web client") {
            Padding = new Padding(12, 10, 12, 10),
            BackColor = UiChrome.LightCanvas
        };

        var layout = new TableLayoutPanel {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Compact navigation bar so the game canvas and hub keep almost the entire window area.
        var toolbarCard = new CardPanel {
            Dock = DockStyle.Fill,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(10, 6, 10, 6)
        };
        var toolbar = new TableLayoutPanel {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 3,
            RowCount = 1,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var leftNav = new FlowLayoutPanel {
            AutoSize = true,
            WrapContents = false,
            Margin = Padding.Empty,
            BackColor = Color.Transparent
        };
        webClientBackBtn = new Button {
            Text = "<",
            AccessibleName = "Back",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(6, 0, 6, 0),
            Enabled = false,
            Margin = new Padding(0, 0, 4, 0)
        };
        webClientBackBtn.Click += (_, _) => {
            if (webClientView?.CoreWebView2 is { CanGoBack: true } core) core.GoBack();
        };
        webClientForwardBtn = new Button {
            Text = ">",
            AccessibleName = "Forward",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(6, 0, 6, 0),
            Enabled = false,
            Margin = new Padding(0, 0, 4, 0)
        };
        webClientForwardBtn.Click += (_, _) => {
            if (webClientView?.CoreWebView2 is { CanGoForward: true } core) core.GoForward();
        };
        webClientReloadBtn = new Button {
            Text = "Reload",
            AutoSize = true,
            Margin = new Padding(0, 0, 8, 0)
        };
        webClientReloadBtn.Click += (_, _) => ReloadWebClient();

        webClientHubBtn = new Button {
            Text = "All modes",
            AutoSize = true,
            Margin = new Padding(0, 0, 4, 0)
        };
        webClientHubBtn.Click += (_, _) => NavigateWebClient(WebClientConfig.BuildHubUri(webClientOrigin));

        webClientLiveBtn = new Button {
            Text = "Live",
            AutoSize = true,
            Margin = new Padding(0, 0, 8, 0)
        };
        webClientLiveBtn.Click += (_, _) => NavigateWebClient(WebClientConfig.BuildLiveUri(webClientOrigin));

        leftNav.Controls.AddRange([webClientBackBtn, webClientForwardBtn, webClientReloadBtn, webClientHubBtn, webClientLiveBtn]);

        webClientUrlLabel = new Label {
            Text = webClientCurrentUri.AbsoluteUri,
            AutoEllipsis = true,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(4, 0, 8, 0),
            BackColor = Color.Transparent
        };

        var rightNav = new FlowLayoutPanel {
            AutoSize = true,
            WrapContents = false,
            Margin = Padding.Empty,
            BackColor = Color.Transparent
        };
        webClientAddressBtn = new Button {
            Text = "Address...",
            AutoSize = true,
            Margin = new Padding(0, 0, 6, 0)
        };
        webClientAddressBtn.Click += (_, _) => EditWebClientAddress();

        webClientBrowserBtn = new Button {
            Text = "Open in browser",
            AutoSize = true,
            Margin = Padding.Empty
        };
        webClientBrowserBtn.Click += (_, _) => OpenCurrentWebClientInBrowser();

        rightNav.Controls.AddRange([webClientAddressBtn, webClientBrowserBtn]);

        toolbar.Controls.Add(leftNav, 0, 0);
        toolbar.Controls.Add(webClientUrlLabel, 1, 0);
        toolbar.Controls.Add(rightNav, 2, 0);
        toolbarCard.Controls.Add(toolbar);

        var viewportFrame = new CardPanel {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = new Padding(1)
        };
        webClientViewport = new Panel {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };

        webClientOverlay = new TableLayoutPanel {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 3,
            Margin = Padding.Empty,
            Padding = new Padding(24)
        };
        webClientOverlay.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        webClientOverlay.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        webClientOverlay.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        webClientOverlay.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        webClientOverlay.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        webClientOverlay.RowStyles.Add(new RowStyle(SizeType.Percent, 55));

        webClientNoticeCard = new CardPanel {
            AutoSize = true,
            MaximumSize = new Size(LogicalToDeviceUnits(560), 0),
            Padding = new Padding(20, 16, 20, 16),
            Margin = Padding.Empty
        };
        var noticeStack = new TableLayoutPanel {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Margin = Padding.Empty,
            BackColor = Color.Transparent
        };
        noticeStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        webClientNoticeTitle = new Label {
            Text = "Civ13 Web Client",
            AutoSize = true,
            Font = new Font("Segoe UI Semibold", 13f),
            Margin = new Padding(0, 0, 0, 6),
            BackColor = Color.Transparent
        };
        webClientNoticeBody = new Label {
            Text = renderMode
                ? $"Built-in web interface for {webClientCurrentUri.AbsoluteUri}. Loads with Microsoft Edge WebView2 when opened."
                : $"Open this tab to play directly via {webClientCurrentUri.AbsoluteUri} inside the launcher.",
            AutoSize = true,
            MaximumSize = new Size(LogicalToDeviceUnits(500), 0),
            Margin = new Padding(0, 0, 0, 12),
            BackColor = Color.Transparent
        };

        var noticeButtons = new FlowLayoutPanel {
            AutoSize = true,
            WrapContents = true,
            Margin = Padding.Empty,
            BackColor = Color.Transparent
        };
        webClientActionBtn = new Button {
            Text = "Load web client",
            AutoSize = true,
            Margin = new Padding(0, 0, 8, 0)
        };
        UiChrome.MakePrimary(webClientActionBtn);
        webClientActionBtn.Click += (_, _) => {
            if (!renderMode) _ = EnsureWebClientAsync(webClientCurrentUri);
        };

        webClientDownloadBtn = new Button {
            Text = "Download WebView2 Runtime",
            AutoSize = true,
            Visible = false,
            Margin = new Padding(0, 0, 8, 0)
        };
        webClientDownloadBtn.Click += (_, _) => Open(
            new ProcessStartInfo(WebClientConfig.RuntimeDownloadUrl) { UseShellExecute = true },
            "the Microsoft Edge WebView2 Runtime download page");

        webClientFallbackBrowserBtn = new Button {
            Text = "Open in browser",
            AutoSize = true,
            Margin = Padding.Empty
        };
        webClientFallbackBrowserBtn.Click += (_, _) => OpenCurrentWebClientInBrowser();

        noticeButtons.Controls.AddRange([webClientActionBtn, webClientDownloadBtn, webClientFallbackBrowserBtn]);
        noticeStack.Controls.Add(webClientNoticeTitle, 0, 0);
        noticeStack.Controls.Add(webClientNoticeBody, 0, 1);
        noticeStack.Controls.Add(noticeButtons, 0, 2);
        webClientNoticeCard.Controls.Add(noticeStack);
        webClientOverlay.Controls.Add(webClientNoticeCard, 1, 1);

        webClientViewport.Controls.Add(webClientOverlay);
        viewportFrame.Controls.Add(webClientViewport);

        layout.Controls.Add(toolbarCard, 0, 0);
        layout.Controls.Add(viewportFrame, 0, 1);
        page.Controls.Add(layout);
        return page;
    }

    private void OnWebClientTabChanged() {
        if (renderMode || webClientDisposed || webClientPage == null) return;
        if (tabs.SelectedTab != webClientPage) return;
        if (!webClientReady && !webClientInitializing)
            _ = EnsureWebClientAsync(webClientPendingUri ?? webClientCurrentUri);
    }

    private void SyncWebClientTheme() {
        if (webClientView == null || webClientView.IsDisposed) return;
        var bg = LauncherSkin.Dark ? LauncherSkin.Canvas : UiChrome.LightCanvas;
        try { webClientView.DefaultBackgroundColor = bg; } catch (ArgumentException) { }
        try {
            if (webClientView.CoreWebView2?.Profile is { } profile) {
                profile.PreferredColorScheme = LauncherSkin.Dark
                    ? CoreWebView2PreferredColorScheme.Dark
                    : CoreWebView2PreferredColorScheme.Light;
            }
        } catch (Exception e) when (e is InvalidOperationException or COMException) { }
    }

    private void SetWebClientNotice(string title, string body, bool showAction, string actionText = "Retry", bool showDownload = false) {
        if (webClientNoticeTitle != null) webClientNoticeTitle.Text = title;
        if (webClientNoticeBody != null) webClientNoticeBody.Text = body;
        if (webClientActionBtn != null) {
            webClientActionBtn.Text = actionText;
            webClientActionBtn.Visible = showAction;
            webClientActionBtn.Enabled = showAction && !webClientInitializing;
        }
        if (webClientDownloadBtn != null) webClientDownloadBtn.Visible = showDownload;
        if (webClientOverlay != null) {
            webClientOverlay.Visible = true;
            webClientOverlay.BringToFront();
        }
        if (webClientView != null && !webClientView.IsDisposed) webClientView.Visible = false;
    }

    private void UpdateWebClientNavButtons() {
        var core = webClientView is { IsDisposed: false } ? webClientView.CoreWebView2 : null;
        if (webClientBackBtn != null) webClientBackBtn.Enabled = core?.CanGoBack == true;
        if (webClientForwardBtn != null) webClientForwardBtn.Enabled = core?.CanGoForward == true;
    }

    private void UpdateWebClientUrlLabel(string? statusSuffix = null) {
        if (webClientUrlLabel == null) return;
        var text = webClientCurrentUri.AbsoluteUri;
        webClientUrlLabel.Text = string.IsNullOrEmpty(statusSuffix) ? text : $"{text}  -  {statusSuffix}";
    }

    private async Task EnsureWebClientAsync(Uri targetUri) {
        if (renderMode || webClientDisposed || IsDisposed || webClientViewport == null) return;
        webClientPendingUri = targetUri;
        if (webClientInitializing) return;
        if (webClientReady && webClientView?.CoreWebView2 is { } existing) {
            existing.Navigate(targetUri.AbsoluteUri);
            return;
        }

        webClientInitializing = true;
        SetWebClientNotice("Connecting to web client", $"Starting embedded view for {targetUri.AbsoluteUri}...", showAction: false);
        UpdateWebClientUrlLabel("Starting...");

        try {
            ConfigureWebView2LoaderPath();
            var userData = WebClientConfig.UserDataFolder(root);
            Directory.CreateDirectory(userData);

            var view = new WebView2 {
                Dock = DockStyle.Fill,
                Visible = false,
                DefaultBackgroundColor = LauncherSkin.Dark ? LauncherSkin.Canvas : UiChrome.LightCanvas
            };
            webClientView = view;
            webClientViewport.Controls.Add(view);

            var env = await CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder: userData);
            if (webClientDisposed || IsDisposed || view.IsDisposed) {
                view.Dispose();
                return;
            }
            await view.EnsureCoreWebView2Async(env);
            if (webClientDisposed || IsDisposed || view.IsDisposed || view.CoreWebView2 == null) {
                view.Dispose();
                return;
            }

            var core = view.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsZoomControlEnabled = true;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsWebMessageEnabled = true;

            SyncWebClientTheme();
            WireWebClientEvents(core);

            webClientReady = true;
            var destination = webClientPendingUri ?? targetUri;
            webClientPendingUri = null;
            webClientCurrentUri = destination;
            UpdateWebClientUrlLabel("Loading...");
            core.Navigate(destination.AbsoluteUri);
            Console.WriteLine("Web client opened: " + destination.AbsoluteUri);
        } catch (WebView2RuntimeNotFoundException) {
            ResetWebClientView();
            navRail.SetStatus(webClientPage, Tone.Busy);
            UpdateWebClientUrlLabel("WebView2 Runtime required");
            SetWebClientNotice(
                "WebView2 Runtime required",
                "The built-in web client uses the Microsoft Edge WebView2 Runtime, which is not installed on this PC. Install it once, or open the web interface in your regular browser.",
                showAction: true, actionText: "Retry", showDownload: true);
            Console.WriteLine("Web client unavailable: Microsoft Edge WebView2 Runtime is not installed.");
        } catch (Exception e) when (e is DllNotFoundException or COMException or IOException or UnauthorizedAccessException or InvalidOperationException) {
            ResetWebClientView();
            navRail.SetStatus(webClientPage, Tone.Bad);
            UpdateWebClientUrlLabel("Unavailable");
            SetWebClientNotice(
                "Could not start built-in web client",
                $"The embedded browser could not start ({e.GetType().Name}: {e.Message}). You can retry or open {targetUri.AbsoluteUri} in your regular browser.",
                showAction: true, actionText: "Retry", showDownload: false);
            Console.WriteLine("Web client failed to start: " + e.Message);
        } finally {
            webClientInitializing = false;
            if (webClientActionBtn != null && webClientActionBtn.Visible) webClientActionBtn.Enabled = true;
            UpdateWebClientNavButtons();
        }
    }

    private void WireWebClientEvents(CoreWebView2 core) {
        core.WebMessageReceived += (_, e) => {
            if (renderMode || webClientDisposed || IsDisposed) return;
            if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source)
                || !WebClientNavigation.SameOrigin(source, webClientOrigin))
                return;
            var message = WebClientBridge.Parse(e.WebMessageAsJson);
            if (message is WebClientStateMessage stateMsg) {
                webClientBridgeSeen = true;
                ApplyWebClientState(stateMsg.State);
            } else if (message is WebClientVoiceMessage voiceMsg) {
                _ = HandleWebClientVoiceStateAsync(voiceMsg.Voice);
            }
        };

        core.NavigationStarting += (_, e) => {
            if (string.IsNullOrWhiteSpace(e.Uri)) return;
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target)) {
                e.Cancel = true;
                return;
            }
            switch (WebClientNavigation.Decide(target, webClientOrigin, isNewWindow: false)) {
                case WebClientNavigationAction.AllowInApp:
                    webClientBridgeSeen = false;
                    if (!WebClientNavigation.SameOrigin(target, webClientOrigin))
                        StopWebClientVoice(notifyPage: false);
                    UpdateWebClientUrlLabel("Loading...");
                    break;
                case WebClientNavigationAction.OpenByond:
                    e.Cancel = true;
                    _ = HandleWebClientByondUriAsync(target);
                    break;
                case WebClientNavigationAction.OpenExternalBrowser:
                    e.Cancel = true;
                    Open(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true }, target.Host);
                    break;
                default:
                    e.Cancel = true;
                    Console.WriteLine($"Web client blocked navigation to unsupported scheme '{target.Scheme}'.");
                    break;
            }
        };

        core.NewWindowRequested += (_, e) => {
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(e.Uri) || !Uri.TryCreate(e.Uri, UriKind.Absolute, out var target)) return;
            switch (WebClientNavigation.Decide(target, webClientOrigin, isNewWindow: true)) {
                case WebClientNavigationAction.AllowInApp:
                    core.Navigate(target.AbsoluteUri);
                    break;
                case WebClientNavigationAction.OpenByond:
                    _ = HandleWebClientByondUriAsync(target);
                    break;
                case WebClientNavigationAction.OpenExternalBrowser:
                    Open(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true }, target.Host);
                    break;
                default:
                    Console.WriteLine($"Web client blocked popup to unsupported scheme '{target.Scheme}'.");
                    break;
            }
        };

        core.PermissionRequested += (_, e) => {
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var source)
                && WebClientNavigation.SameOrigin(source, webClientOrigin)
                && e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead) {
                e.State = CoreWebView2PermissionState.Allow;
            }
        };

        core.SourceChanged += (_, _) => {
            if (Uri.TryCreate(core.Source, UriKind.Absolute, out var current))
                webClientCurrentUri = current;
            UpdateWebClientUrlLabel();
            UpdateWebClientNavButtons();
        };

        core.HistoryChanged += (_, _) => UpdateWebClientNavButtons();

        core.NavigationCompleted += (_, e) => {
            UpdateWebClientNavButtons();
            if (e.IsSuccess) {
                if (webClientView != null && !webClientView.IsDisposed) {
                    webClientView.Visible = true;
                    webClientView.BringToFront();
                }
                if (webClientOverlay != null) webClientOverlay.Visible = false;
                navRail.SetStatus(webClientPage, Tone.Good);
                UpdateWebClientUrlLabel();
                if (WebClientNavigation.SameOrigin(webClientCurrentUri, webClientOrigin)) {
                    SendWebClientHello();
                    if (!webClientBridgeSeen && WebClientPresence.FromUrl(webClientCurrentUri, webClientOrigin) is { } inferred)
                        ApplyWebClientState(inferred, fromUrlFallback: true);
                }
                return;
            }
            if (e.WebErrorStatus is CoreWebView2WebErrorStatus.OperationCanceled or CoreWebView2WebErrorStatus.ConnectionAborted) {
                UpdateWebClientUrlLabel();
                return;
            }
            navRail.SetStatus(webClientPage, Tone.Bad);
            UpdateWebClientUrlLabel($"Load failed ({e.WebErrorStatus})");
            Console.WriteLine($"Web client could not load {webClientCurrentUri.AbsoluteUri}: {e.WebErrorStatus}");
            if (webClientView == null || !webClientView.Visible) {
                SetWebClientNotice(
                    "Could not reach web client",
                    $"Could not load {webClientCurrentUri.AbsoluteUri} ({e.WebErrorStatus}). Check your connection, try Reload, or open it in your regular browser.",
                    showAction: true, actionText: "Retry", showDownload: false);
            }
        };

        core.ProcessFailed += (_, e) => {
            if (webClientDisposed || IsDisposed) return;
            Console.WriteLine($"Web client browser process exited ({e.ProcessFailedKind}).");
            StopWebClientVoice(notifyPage: false);
            ClearWebClientPresence();
            ResetWebClientView();
            navRail.SetStatus(webClientPage, Tone.Bad);
            UpdateWebClientUrlLabel("Process stopped");
            SetWebClientNotice(
                "Web client stopped unexpectedly",
                $"The embedded browser process exited ({e.ProcessFailedKind}). Click Reload web client to start a fresh session.",
                showAction: true, actionText: "Reload web client", showDownload: false);
        };
    }

    private void NavigateWebClient(Uri target) {
        webClientCurrentUri = target;
        UpdateWebClientUrlLabel();
        if (renderMode) return;
        if (webClientReady && webClientView?.CoreWebView2 is { } core) {
            core.Navigate(target.AbsoluteUri);
        } else {
            _ = EnsureWebClientAsync(target);
        }
    }

    private void ReloadWebClient() {
        if (renderMode) return;
        if (webClientReady && webClientView?.CoreWebView2 is { } core) {
            UpdateWebClientUrlLabel("Reloading...");
            core.Reload();
        } else {
            _ = EnsureWebClientAsync(webClientCurrentUri);
        }
    }

    private void OpenCurrentWebClientInBrowser() {
        var uri = webClientCurrentUri;
        if (uri.Scheme is not ("https" or "http")) uri = new Uri(webClientSettings.StartUrl);
        Open(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }, uri.Host);
    }

    private void EditWebClientAddress() {
        var localCandidate = WebClientConfig.TryDiscoverLocalUrl(host?.Control?.Group?.Config);
        using var dialog = new WebClientAddressDialog(webClientSettings.StartUrl, localCandidate);
        if (LauncherSkin.Show(dialog, this) != DialogResult.OK || dialog.SelectedUri == null) return;

        var chosen = dialog.SelectedUri;
        webClientSettings = new WebClientSettings(chosen.AbsoluteUri);
        webClientOrigin = WebClientConfig.OriginOf(chosen);
        webClientCurrentUri = chosen;
        try {
            if (string.Equals(chosen.AbsoluteUri, WebClientConfig.DefaultUrl, StringComparison.OrdinalIgnoreCase))
                WebClientConfig.Reset(root);
            else
                WebClientConfig.Save(root, webClientSettings);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) {
            ReportError("Could not save web client address", e);
        }
        NavigateWebClient(chosen);
    }

    private async Task HandleWebClientByondUriAsync(Uri uri) {
        if (!WebClientNavigation.TryParseByondUri(uri, out var target) || target == null) {
            Console.WriteLine("Web client ignored malformed byond:// address.");
            return;
        }
        if (!WebClientNavigation.IsAllowedByondHost(target.Host, webClientOrigin)) {
            Console.WriteLine($"Web client refused unapproved BYOND host '{target.Host}'.");
            UpdateWebClientUrlLabel($"Refused unapproved host {target.Host}");
            return;
        }
        if (byond == null) {
            Console.WriteLine($"BYOND client is not set up yet. Click Set up BYOND in the header to join {target.Host}:{target.Port}.");
            UpdateWebClientUrlLabel("Set up BYOND in the header to join via Dream Seeker");
            return;
        }
        try {
            string resolvedIp;
            if (WebClientConfig.IsLoopbackHost(target.Host)) {
                resolvedIp = "127.0.0.1";
            } else {
                UpdateWebClientUrlLabel($"Verifying {target.Host}...");
                var endpoint = await Connection.ResolveHost(target.Host);
                resolvedIp = endpoint.Validate(target.Host);
            }
            var requirement = Program.RequiredByond();
            var start = WebClientNavigation.PrepareByondLaunch(
                byond,
                requirement,
                path => desktop.Matches(path, requirement),
                resolvedIp,
                target.Port);
            using var game = Process.Start(start) ?? throw new IOException("Dream Seeker did not start.");
            Console.WriteLine($"Started BYOND from web client for {target.Host}:{target.Port} ({resolvedIp}).");
            UpdateWebClientUrlLabel($"Started BYOND for {target.Host}:{target.Port}");
        } catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException) {
            Console.WriteLine($"Could not start BYOND for {target.Host}:{target.Port}: {e.Message}");
            UpdateWebClientUrlLabel("Could not start BYOND");
        }
    }

    private void ResetWebClientView() {
        webClientReady = false;
        var view = webClientView;
        webClientView = null;
        if (view != null) {
            try { webClientViewport?.Controls.Remove(view); } catch (ObjectDisposedException) { }
            try { view.Dispose(); } catch (Exception) { }
        }
    }

    private void DisposeWebClient() {
        webClientDisposed = true;
        StopWebClientVoice(notifyPage: false);
        ClearWebClientPresence();
        ResetWebClientView();
    }

    private void PostWebClientJson(string json) {
        if (renderMode || webClientDisposed || IsDisposed) return;
        if (webClientView is not { IsDisposed: false, CoreWebView2: { } core }) return;
        if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var source)
            || !WebClientNavigation.SameOrigin(source, webClientOrigin))
            return;
        try { core.PostWebMessageAsJson(json); }
        catch (Exception e) when (e is InvalidOperationException or COMException) { }
    }

    private void SendWebClientHello() {
        var voiceAvailable = OperatingSystem.IsWindows() && ageConfirmed && VoiceChat.Installed() != null;
        PostWebClientJson(WebClientBridge.HelloJson(presence != null, voiceAvailable));
    }

    internal void OnWebClientSocialOrVoiceChanged() {
        if (renderMode || webClientDisposed || IsDisposed) return;
        if (webClientReady) SendWebClientHello();
        SyncWebClientPresence();
        if (webClientState is { Playing: true } state) {
            if (CanUseWebClientVoice()) {
                if (!webClientVoiceActive) RequestWebClientVoiceAttach(state);
            } else if (webClientVoiceActive) {
                StopWebClientVoice(notifyPage: true);
            }
        }
    }

    private bool CanUseWebClientVoice() =>
        !renderMode && !webClientDisposed && !nativeGameRunning && OperatingSystem.IsWindows()
        && ageConfirmed && VoiceChat.Installed() != null;

    private void ApplyWebClientState(WebClientActivityState next, bool fromUrlFallback = false) {
        var previous = webClientState;
        var modeChanged = previous == null
            || previous.Tab != next.Tab
            || previous.GameId != next.GameId
            || previous.Playing != next.Playing;
        if (modeChanged) webClientStateSince = DateTimeOffset.UtcNow;
        webClientState = next;
        SyncWebClientPresence();

        if (fromUrlFallback) {
            if (!next.Playing && webClientVoiceActive) StopWebClientVoice(notifyPage: false);
            return;
        }

        if (next.Playing && CanUseWebClientVoice()) {
            var landChanged = webClientVoiceActive && !string.Equals(webClientVoiceLand, next.Land, StringComparison.OrdinalIgnoreCase);
            if (!webClientVoiceActive || landChanged)
                RequestWebClientVoiceAttach(next);
        } else if (webClientVoiceActive) {
            StopWebClientVoice(notifyPage: true);
        }
    }

    private void SyncWebClientPresence() {
        if (renderMode || webClientDisposed || IsDisposed || nativeGameRunning) return;
        if (presence == null || webClientState == null) return;
        if (!webClientReady) return;
        presence.PlayingWeb(webClientState, webClientStateSince);
    }

    private void ClearWebClientPresence() {
        webClientState = null;
        webClientBridgeSeen = false;
        if (!renderMode && !IsDisposed && !nativeGameRunning) presence?.Browsing();
    }

    private void RequestWebClientVoiceAttach(WebClientActivityState state) {
        if (!CanUseWebClientVoice()) return;
        StopWebClientVoice(notifyPage: false);
        var key = VoiceChat.NewKey();
        webClientVoiceKey = key;
        webClientVoiceLand = state.Land;
        webClientVoiceActive = true;
        PostWebClientJson(WebClientBridge.VoiceAttachJson(key, ageConfirmed));
    }

    private async Task HandleWebClientVoiceStateAsync(WebClientVoiceState voice) {
        if (renderMode || webClientDisposed || IsDisposed) return;
        if (!voice.Attached) {
            if (!string.IsNullOrWhiteSpace(voice.Error))
                Console.WriteLine("Web client voice unavailable: " + voice.Error);
            StopWebClientVoice(notifyPage: false);
            return;
        }
        var key = webClientVoiceKey;
        if (!webClientVoiceActive || !VoiceChat.ValidKey(key) || !CanUseWebClientVoice()) return;
        if (string.IsNullOrWhiteSpace(voice.Host) || voice.Port is not ({ } port and >= 1 and <= 65535)) return;
        if (!WebClientNavigation.IsAllowedByondHost(voice.Host, webClientOrigin)) {
            Console.WriteLine($"Web client voice refused unapproved host '{voice.Host}'.");
            return;
        }
        if (VoiceChat.Installed() is not { } exe) return;
        var level = VoiceChat.DeclaredLevel(exe);
        try {
            string resolvedIp;
            if (WebClientConfig.IsLoopbackHost(voice.Host)) {
                resolvedIp = "127.0.0.1";
            } else {
                var endpoint = await Connection.ResolveHost(voice.Host);
                resolvedIp = endpoint.Validate(voice.Host);
            }
            if (webClientDisposed || IsDisposed || !webClientVoiceActive || webClientVoiceKey != key) return;
            var watchPid = Environment.ProcessId;
            var process = VoiceChat.StartDirect(resolvedIp, port, exe, key!, Console.Out, level, restart: false, watchPid: watchPid);
            if (process == null) return;
            if (level <= 0) {
                process.Dispose();
                return;
            }
            var firstRun = VoiceRun.Attach(process, level);
            VoiceRun? RestartWebVoice() {
                if (!webClientVoiceActive || webClientVoiceKey != key || webClientDisposed || IsDisposed) return null;
                var currentExe = VoiceChat.Installed();
                var currentLevel = currentExe == null ? 0 : VoiceChat.DeclaredLevel(currentExe);
                if (currentExe == null || currentLevel <= 0) return null;
                var again = VoiceChat.StartDirect(resolvedIp, port, currentExe, key!, Console.Out, currentLevel, restart: true, watchPid: watchPid);
                return again == null ? null : VoiceRun.Attach(again, currentLevel);
            }
            var session = new VoiceSession(
                RestartWebVoice,
                () => webClientVoiceActive && webClientVoiceKey == key && !webClientDisposed && !IsDisposed,
                () => { },
                firstRun);
            webClientVoiceSession = session;
            AttachVoice(session);
        } catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException) {
            Console.WriteLine($"Web client voice failed to connect to {voice.Host}:{port}: {e.Message}");
        }
    }

    private void StopWebClientVoice(bool notifyPage) {
        var wasActive = webClientVoiceActive;
        webClientVoiceActive = false;
        webClientVoiceKey = null;
        webClientVoiceLand = null;
        if (notifyPage && wasActive) PostWebClientJson(WebClientBridge.VoiceDetachJson());
        var session = webClientVoiceSession;
        webClientVoiceSession = null;
        if (session == null) return;
        try { session.Leave(); } catch (Exception) { }
        if (ReferenceEquals(voiceSession, session)) {
            voiceDialog?.Close();
            voiceDialog = null;
            voiceSession = null;
            UpdateVoiceLink();
        }
        try { session.Dispose(); } catch (Exception) { }
    }

    private void OpenWebClientForJoinIntent(GameTarget target) {
        if (renderMode || webClientPage == null) return;
        var destination = WebClientPresence.TargetUrlForJoin(webClientOrigin, target);
        Console.WriteLine($"BYOND is not set up; opening {target.Name} in the built-in web client ({destination.AbsoluteUri}).");
        tabs.SelectedTab = webClientPage;
        NavigateWebClient(destination);
    }
}

internal sealed class WebClientAddressDialog : Form {
    private readonly TextBox urlBox;
    private readonly Label errorLabel;
    internal Uri? SelectedUri { get; private set; }

    internal WebClientAddressDialog(string currentUrl, Uri? localCandidate) {
        Text = "Web client address";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(LogicalToDeviceUnits(520), LogicalToDeviceUnits(localCandidate != null ? 215 : 185));

        var layout = new TableLayoutPanel {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(14, 12, 14, 12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var hint = new Label {
            Text = "Enter an https:// web client address (or a local http://127.0.0.1 address while hosting).",
            AutoSize = true,
            MaximumSize = new Size(LogicalToDeviceUnits(488), 0),
            Margin = new Padding(0, 0, 0, 8)
        };
        urlBox = new TextBox {
            Text = currentUrl,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 6)
        };

        errorLabel = new Label {
            Text = "",
            AutoSize = true,
            ForeColor = UiChrome.DangerLight,
            MaximumSize = new Size(LogicalToDeviceUnits(488), 0),
            Margin = new Padding(0, 0, 0, 8)
        };

        var presets = new FlowLayoutPanel {
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        var defaultBtn = new Button {
            Text = "Default (discord-app.valzargaming.com)",
            AutoSize = true,
            Margin = new Padding(0, 0, 6, 0)
        };
        defaultBtn.Click += (_, _) => {
            urlBox.Text = WebClientConfig.DefaultUrl;
            errorLabel.Text = "";
        };
        presets.Controls.Add(defaultBtn);
        if (localCandidate != null) {
            var localBtn = new Button {
                Text = $"Local host ({localCandidate.Authority})",
                AutoSize = true,
                Margin = Padding.Empty
            };
            localBtn.Click += (_, _) => {
                urlBox.Text = localCandidate.AbsoluteUri;
                errorLabel.Text = "";
            };
            presets.Controls.Add(localBtn);
        }

        var actions = new FlowLayoutPanel {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Margin = Padding.Empty
        };
        var cancelBtn = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, Margin = Padding.Empty };
        var saveBtn = new Button { Text = "Save and open", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
        UiChrome.MakePrimary(saveBtn);
        saveBtn.Click += (_, _) => {
            if (!WebClientConfig.TryNormalizeUrl(urlBox.Text, out var normalized, out var error)) {
                errorLabel.Text = error ?? "Invalid address.";
                return;
            }
            SelectedUri = normalized;
            DialogResult = DialogResult.OK;
            Close();
        };
        actions.Controls.Add(cancelBtn);
        actions.Controls.Add(saveBtn);

        layout.Controls.Add(hint, 0, 0);
        layout.Controls.Add(urlBox, 0, 1);
        layout.Controls.Add(presets, 0, 2);
        layout.Controls.Add(errorLabel, 0, 3);
        layout.Controls.Add(actions, 0, 4);
        Controls.Add(layout);

        AcceptButton = saveBtn;
        CancelButton = cancelBtn;
    }
}
