using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;

namespace Civ13.Launcher.Gui;

// Games tab: every standalone game this host can run beside its main world, each switched on and off, with the four
// parts of its guide. The host script says what a switch will do before anything changes. Once a game is on, the Host
// server tab runs it like the main world (its Server row).
internal sealed partial class LauncherWindow {
    private TabPage? gamesPage;
    private StatusLine? gamesState;
    private ListView? gamesList;
    private Label? gamesAbout, gamesGuideTitle;
    private Button? gamesOn, gamesOff, gamesShow;
    private HostedGames? games;
    private bool gamesBusy, gamesFilling;
    private string? gamesSelected;
    private Task gamesRefresh = Task.CompletedTask;

    private TabPage BuildGamesPage(HostControl control) {
        var page = gamesPage = new TabPage("Games") { Padding = new Padding(16, 12, 16, 12), BackColor = UiChrome.LightCanvas };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = Color.Transparent };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(Control row, SizeType size = SizeType.AutoSize) {
            layout.RowStyles.Add(size == SizeType.Percent ? new RowStyle(size, 100) : new RowStyle(size));
            layout.Controls.Add(row);
        }
        Row(UiChrome.PageHeader(this, "Games", "Optional standalone servers beside the main world. Switched-off games keep their folders, settings, and saves."));

        var controlCard = new CardPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 0, 0, 8), Padding = new Padding(12, 8, 12, 8) };
        var controlStack = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
        controlStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        gamesState = new StatusLine { Margin = new Padding(0, 0, 0, 4) };
        gamesState.Set(Tone.Idle, Glyph.Arc, "Checking", "");
        controlStack.Controls.Add(gamesState);

        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, BackColor = Color.Transparent };
        gamesOn = new Button { Text = "Switch on…", AutoSize = true, Enabled = false, Margin = new Padding(0, 4, 6, 2) };
        UiChrome.MakePrimary(gamesOn);
        gamesOn.Click += async (_, _) => await SwitchGame(control, true);
        gamesOff = new Button { Text = "Switch off…", AutoSize = true, Enabled = false, Margin = new Padding(0, 4, 6, 2) };
        gamesOff.Click += async (_, _) => await SwitchGame(control, false);
        gamesShow = new Button { Text = "Show on Host server", AutoSize = true, Enabled = false, Margin = new Padding(0, 4, 0, 2) };
        gamesShow.Click += (_, _) => ShowGameServer();
        buttons.Controls.AddRange([gamesOn, gamesOff, gamesShow]);
        controlStack.Controls.Add(buttons);
        controlCard.Controls.Add(controlStack);
        Row(controlCard);

        gamesList = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false,
            HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, UseCompatibleStateImageBehavior = false, ShowItemToolTips = true, BorderStyle = BorderStyle.None };
        foreach (var (title, width) in new[] { ("Game", 200), ("Switch", 90), ("State", 110), ("Port", 60), ("Players", 60), ("Needs you", 330) })
            gamesList.Columns.Add(title, width);
        gamesList.ClientSizeChanged += (_, _) => {
            if (gamesList.Columns.Count == 0) return;
            var used = 0;
            for (var i = 0; i < gamesList.Columns.Count - 1; i++) used += gamesList.Columns[i].Width;
            gamesList.Columns[^1].Width = Math.Max(120, gamesList.ClientSize.Width - used);
        };
        gamesList.SelectedIndexChanged += (_, _) => {
            if (gamesFilling) return;
            gamesSelected = SelectedGame()?.Id ?? gamesSelected;
            UpdateGamesButtons();
        };
        var listCard = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 6), Padding = new Padding(1) };
        listCard.Controls.Add(gamesList);
        Row(listCard, SizeType.Percent);

        gamesAbout = new Label { AutoSize = true, Margin = new Padding(0, 8, 0, 4), UseMnemonic = false };
        Row(gamesAbout);
        // The guide of the game chosen above, one link for each part, then the page about all of them.
        var guide = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
        gamesGuideTitle = new Label { AutoSize = true, Margin = new Padding(0, 4, 6, 4), Text = "Guide:", UseMnemonic = false };
        guide.Controls.Add(gamesGuideTitle);
        foreach (var part in LocalGames.GuideParts) {
            var link = new LinkLabel { Text = part, AutoSize = true, Margin = new Padding(6, 4, 6, 4) };
            link.LinkClicked += (_, _) => { if (SelectedGame() is { } game) OpenGuide(game.Id, part); };
            guide.Controls.Add(link);
        }
        var all = new LinkLabel { Text = "All games", AutoSize = true, Margin = new Padding(18, 4, 0, 4) };
        all.LinkClicked += (_, _) => OpenGuide(null, null);
        guide.Controls.Add(all);
        Row(guide);

        page.Controls.Add(layout);
        // A label wraps only inside a width.
        layout.SizeChanged += (_, _) => { foreach (var label in layout.Controls.OfType<Label>()) label.MaximumSize = new Size(Math.Max(100, layout.ClientSize.Width - 4), 0); };
        var poll = new System.Windows.Forms.Timer { Interval = 5000, Enabled = true };
        poll.Tick += async (_, _) => { if (tabs.SelectedTab == page) await RefreshGames(control); };
        page.Enter += async (_, _) => await RefreshGames(control);
        _ = RefreshGames(control);
        return page;
    }

    private void OpenGuide(string? game, string? part) =>
        Open(new ProcessStartInfo(LocalGames.GuideUrl(game, part)) { UseShellExecute = true }, "the hosting guide");

    private Task RefreshGames(HostControl control, Func<Task<HostedGames>>? read = null) {
        if (gamesBusy || !gamesRefresh.IsCompleted) return Task.CompletedTask;
        return gamesRefresh = ReadGames(control, read);
    }

    private async Task ReadGames(HostControl control, Func<Task<HostedGames>>? read) {
        HostedGames found;
        try { found = read != null ? await read() : await Task.Run(() => LocalGames.Read(control)); }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { found = new HostedGames(false, [], e.Message); }
        // A list that could not be read keeps the last rows, with no button to press on them.
        games = found.Ok || games == null ? found : found with { Games = games.Games };
        if (!gamesBusy) {
            var (tone, glyph, pill) = GamesLook(games);
            gamesState?.Set(tone, glyph, pill, games.Describe());
            if (gamesPage != null) navRail.SetStatus(gamesPage, tone);
        }
        FillGamesList();
        UpdateGamesButtons();
    }

    private static (Tone Tone, Glyph Glyph, string Pill) GamesLook(HostedGames games) {
        if (!games.Ok) return (Tone.Bad, Glyph.Alert, "Unavailable");
        if (games.Games.Any(game => game.Problem != null)) return (Tone.Bad, Glyph.Alert, "Needs attention");
        if (games.Games.Any(game => game.InMotion)) return (Tone.Busy, Glyph.Arc, "Working");
        return games.Games.Any(game => !game.IsMain && game.Enabled) ? (Tone.Good, Glyph.Dot, "On") : (Tone.Idle, Glyph.Ring, "Off");
    }

    private HostedGame? SelectedGame() => gamesList is { SelectedItems.Count: > 0 } ? gamesList.SelectedItems[0].Tag as HostedGame : null;

    // The launcher's own name for the main world (host.json), beside which the script's says only what it is.
    private string GameName(HostedGame game) => game.IsMain ? hostMain?.Name ?? game.Name : game.Name;

    private void FillGamesList() {
        if (gamesList == null) return;
        gamesFilling = true;
        gamesList.BeginUpdate();
        try {
            gamesList.Items.Clear();
            ListViewItem? chosen = null;
            foreach (var game in games?.Games ?? []) {
                var item = new ListViewItem([GameName(game), game.SwitchText, game.StateText, game.PortText, game.PlayersText, game.Problem ?? ""]) {
                    Tag = game, ToolTipText = GameName(game) + "\n" + game.Describe() };
                gamesList.Items.Add(item);
                // The main world is not switched here, so the first game under it is chosen.
                if (game.Id == gamesSelected || (gamesSelected == null && chosen == null && !game.IsMain)) chosen = item;
            }
            chosen ??= gamesList.Items.Count > 0 ? gamesList.Items[0] : null;
            if (chosen != null) chosen.Selected = true;
            gamesSelected = (chosen?.Tag as HostedGame)?.Id ?? gamesSelected;
        } finally {
            gamesList.EndUpdate();
            gamesFilling = false;
        }
    }

    private void UpdateGamesButtons() {
        var game = SelectedGame();
        var usable = !gamesBusy && !groupScriptRunning && games is { Ok: true } && game != null;
        if (gamesOn != null) gamesOn.Enabled = usable && game!.CanSwitchOn;
        if (gamesOff != null) gamesOff.Enabled = usable && game!.CanSwitchOff;
        if (gamesShow != null) gamesShow.Enabled = game != null && ServerOf(game) >= 0;
        if (gamesAbout != null) gamesAbout.Text = game?.Describe() ?? "";
        if (gamesGuideTitle != null) gamesGuideTitle.Text = game == null ? "Guide:" : GameName(game) + " guide:";
    }

    private int ServerOf(HostedGame game) => game.IsMain ? 0
        : game.Config is { } config ? servedGroups.ToList().FindIndex(served => string.Equals(Path.GetFullPath(served.Group.Config), Path.GetFullPath(config), StringComparison.OrdinalIgnoreCase)) : -1;

    private void ShowGameServer() {
        if (SelectedGame() is not { } game || hostPage == null || ServerOf(game) is not (>= 0 and var index)) return;
        if (index < groupPicker.Items.Count) groupPicker.SelectedIndex = index;
        tabs.SelectedTab = hostPage;
    }

    private async Task SwitchGame(HostControl control, bool on) {
        if (gamesBusy || groupScriptRunning || gamesState == null || SelectedGame() is not { } game) return;
        var name = GameName(game);
        var title = $"Switch {(on ? "on" : "off")} {name}";
        gamesBusy = groupScriptRunning = true;
        ApplyHostGates();
        UpdateGamesButtons();
        string? line = null;
        try {
            gamesState.Set(Tone.Busy, Glyph.Arc, "Checking", $"Asking what switching {name} {(on ? "on" : "off")} will do...");
            var asked = await Task.Run(() => LocalGames.Switch(control, game.Id, on, false));
            if (!asked.Plan.Ok || asked.Plan.Problems.Count > 0) {
                MessageBox.Show(this, GroupPorts.Describe(asked.Plan), title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (asked.Plan.Already) { line = LocalGames.Describe(name, on, asked); return; }
            if (MessageBox.Show(this, GroupPorts.Describe(asked.Plan) + Environment.NewLine + Environment.NewLine + $"Switch {name} {(on ? "on" : "off")}?",
                    title, MessageBoxButtons.OKCancel, on ? MessageBoxIcon.Question : MessageBoxIcon.Warning, on ? MessageBoxDefaultButton.Button1 : MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            gamesState.Set(Tone.Busy, Glyph.Arc, "Working", on ? $"Switching {name} on; the first time makes its folders, which can take several minutes..." : $"Switching {name} off...");
            var done = await Task.Run(() => LocalGames.Switch(control, game.Id, on, true));
            line = LocalGames.Describe(name, on, done);
            // A new game is served from the host service's next start. The worlds keep running through it.
            if (done.Plan.Accepted && done.RestartHost) {
                gamesState.Set(Tone.Busy, Glyph.Arc, "Working", "Restarting the host service, which leaves the worlds running...");
                var (exit, _) = await RunGroupScript(control, "restart-host", false);
                if (exit != 0) line += $" The host service did not restart (exit {exit}): use Restart host service on the Host server tab.";
            }
            if (done.Plan.Accepted) ReadGroups();
        } catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or JsonException or InvalidDataException) {
            line = title + ": " + e.Message;
        } finally {
            groupScriptRunning = false;
            ApplyHostGates();
            // Discard an earlier poll's display while the switch is still busy, then ask again.
            try { await gamesRefresh; }
            finally { gamesBusy = false; }
            await RefreshGames(control);
            if (line != null) {
                HostLine(line);
                gamesState.SetDetail(line + Environment.NewLine + gamesState.Detail);
            }
        }
    }
}
