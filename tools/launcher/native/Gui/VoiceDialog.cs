using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace Civ13.Launcher.Gui;

// Voice (footer "Voice"): the running game's voice chat through the voice
// app. Mute my microphone, deafen, incoming volume, hybrid voice anonymizer
// (Neural GPU + 10.6 ms C++20 DSP fallback), who is talking now in region
// voice and team radio, Leave voice, and any voice-app error with Retry.
// Same controls as the Team chat window. Nothing here is logged.
internal sealed class VoiceDialog : Form {
    private readonly VoiceSession voice;
    private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(3, 4, 0, 6) };
    private readonly CheckBox mute = new() { Text = "Mute my microphone", AutoSize = true, Margin = new Padding(3, 3, 14, 3) };
    private readonly CheckBox deafen = new() { Text = "Deafen (hear no one)", AutoSize = true, Margin = new Padding(3, 3, 14, 3) };
    private readonly Label volumeLabel = new() { Text = "Incoming volume (%)", AutoSize = true, Margin = new Padding(3, 6, 6, 0) };
    private readonly NumericUpDown volume = new() { Minimum = 0, Maximum = VoiceWire.MaxVolume, Increment = 10, Value = 100, Width = 70 };

    // Hybrid voice anonymizer controls (ARC Raiders-style persona + channel scope)
    private readonly Label anonHeader = new() { Text = "Voice anonymizer", AutoSize = true, Margin = new Padding(3, 8, 0, 2) };
    private readonly Label presetLabel = new() { Text = "Persona", AutoSize = true, Margin = new Padding(3, 6, 6, 0) };
    private readonly ComboBox presetBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    private readonly Button rerollSeed = new() { Text = "Re-roll", AutoSize = true, Margin = new Padding(6, 2, 0, 0) };
    private readonly Label scopeLabel = new() { Text = "Scope", AutoSize = true, Margin = new Padding(3, 6, 6, 0) };
    private readonly ComboBox scopeBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 128 };
    private readonly Label engineLabel = new() { Text = "Engine", AutoSize = true, Margin = new Padding(10, 6, 6, 0) };
    private readonly ComboBox engineBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 148 };
    private readonly CheckBox preview = new() { Text = "Preview my voice (headphones)", AutoSize = true, Margin = new Padding(3, 3, 10, 2) };
    private readonly Label anonStatus = new() { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(3, 2, 0, 4) };

    private readonly Label talkingLabel = new() { Text = "Talking now", AutoSize = true, Margin = new Padding(3, 8, 0, 2) };
    private readonly ListBox talking = new() { Width = 420, Height = 96, IntegralHeight = false, SelectionMode = SelectionMode.None };
    private readonly Label problem = new() { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(3, 8, 0, 4), Visible = false };
    private readonly Button retry = new() { Text = "Retry", AutoSize = true, Visible = false };
    private readonly Button leave = new() { Text = "Leave voice", AutoSize = true };
    private readonly Label hint = new() { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(3, 6, 0, 0) };
    private readonly FlowLayoutPanel switches, level, anonRow1, anonRow2;
    private bool updating;

    public VoiceDialog(VoiceSession voice, Func<Task<string?>> reinstall) {
        this.voice = voice;
        Text = "Voice";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = true;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;

        foreach (var p in VoiceAnonymizerSettings.Presets) presetBox.Items.Add(p.Label);
        scopeBox.Items.AddRange(["Off", "Proximity only", "All channels"]);
        engineBox.Items.AddRange(["Auto (GPU -> DSP)", "Neural GPU", "Low-Latency DSP"]);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(10) };
        switches = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        switches.Controls.AddRange([mute, deafen]);
        level = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        level.Controls.AddRange([volumeLabel, volume]);
        anonRow1 = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 0) };
        anonRow1.Controls.AddRange([presetLabel, presetBox, rerollSeed]);
        anonRow2 = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 0) };
        anonRow2.Controls.AddRange([scopeLabel, scopeBox, engineLabel, engineBox]);
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 0) };
        buttons.Controls.AddRange([retry, leave]);
        layout.Controls.AddRange([
            status, switches, level,
            anonHeader, anonRow1, anonRow2, preview, anonStatus,
            talkingLabel, talking, problem, buttons, hint
        ]);
        Controls.Add(layout);
        hint.Text = "Hold F4 for radio, F5 to talk to players in sight, and F6 for team radio (OOC > Keybindings). Leave voice closes voice chat for this game only; the game keeps running.";

        mute.CheckedChanged += (_, _) => { if (!updating) voice.SetMuted(mute.Checked); };
        deafen.CheckedChanged += (_, _) => { if (!updating) voice.SetDeafened(deafen.Checked); };
        volume.ValueChanged += (_, _) => { if (!updating) voice.SetVolume((int)volume.Value); };
        presetBox.SelectedIndexChanged += (_, _) => {
            if (updating || presetBox.SelectedIndex < 0) return;
            voice.SetAnonPreset(presetBox.SelectedIndex);
            Refresh();
        };
        rerollSeed.Click += (_, _) => {
            if (updating) return;
            var next = unchecked((uint)Random.Shared.Next(1, int.MaxValue));
            voice.SetAnonSeed(next);
            if (voice.AnonPreset != 7) voice.SetAnonPreset(7);
            Refresh();
        };
        scopeBox.SelectedIndexChanged += (_, _) => {
            if (updating || scopeBox.SelectedIndex < 0) return;
            voice.SetAnonScope((VoiceAnonymizerScope)scopeBox.SelectedIndex);
            Refresh();
        };
        engineBox.SelectedIndexChanged += (_, _) => {
            if (updating || engineBox.SelectedIndex < 0) return;
            voice.SetAnonEngine((VoiceAnonymizerEngine)engineBox.SelectedIndex);
            Refresh();
        };
        preview.CheckedChanged += (_, _) => { if (!updating) voice.SetAnonPreview(preview.Checked); };
        retry.Click += async (_, _) => { retry.Enabled = false; try { await voice.RetryNow(reinstall); } finally { if (!IsDisposed) Refresh(); } };
        leave.Click += (_, _) => {
            if (voice.CanJoin) voice.Restart();
            else voice.Leave();
            Refresh();
        };
        voice.Changed += Refresh;
        FormClosed += (_, _) => {
            if (voice.AnonPreview) voice.SetAnonPreview(false);
            voice.Changed -= Refresh;
        };
        Refresh();
    }

    // The status line for a state.
    internal static string StatusText(VoiceState state, bool busy, string transport = "") => busy ? "Reinstalling the voice app..." : state switch {
        VoiceState.Starting or VoiceState.Waiting => "Voice: waiting for the game and Civ13's voice service.",
        VoiceState.Connecting => transport == "rigmesh" ? "Voice: connecting to Rigmesh private voice." : "Voice: connecting to Discord.",
        VoiceState.Connected => transport switch {
            "rigmesh" => "Voice: connected (Rigmesh Private, server-enforced proximity & radio).",
            "hybrid" => "Voice: connected (Rigmesh Private audio + Discord team chat).",
            _ => "Voice: connected to region voice and your team radio.",
        },
        VoiceState.Disconnected => "Voice: disconnected. It reconnects when it can.",
        VoiceState.Left => "You left voice chat. The game keeps running.",
        _ => "Voice chat is not running.",
    };

    internal static string AnonStatusText(string activeEngine, int latencyTenthsMs, bool gpuReady, int preset, uint seed) {
        if (activeEngine == "off" || preset <= 0) return "Anonymizer: off (0.0 ms bypass).";
        var ms = (latencyTenthsMs / 10.0).ToString("0.0", CultureInfo.InvariantCulture);
        var eng = activeEngine == "neural"
            ? "Neural GPU"
            : (gpuReady ? "Low-Latency DSP (GPU ready)" : "Low-Latency DSP");
        var seedNote = preset == 7 ? $" - seed #{seed.ToString(CultureInfo.InvariantCulture)}" : "";
        return $"Anonymizer: {eng} ({ms} ms){seedNote}.";
    }

    internal static string SpeakerText(VoiceSpeaker s) => (s.Id == 0 ? "You" : s.Name) + (s.Team ? " (team radio)" : " (region voice)");

    private new void Refresh() {
        if (IsDisposed) return;
        updating = true;
        try {
            status.Text = StatusText(voice.State, voice.Busy, voice.Transport);
            var controls = voice.Controls;
            mute.Checked = voice.Muted;
            deafen.Checked = voice.Deafened;
            volume.Value = voice.Volume;
            presetBox.SelectedIndex = Math.Clamp(voice.AnonPreset, 0, presetBox.Items.Count - 1);
            scopeBox.SelectedIndex = Math.Clamp((int)voice.AnonScope, 0, scopeBox.Items.Count - 1);
            engineBox.SelectedIndex = Math.Clamp((int)voice.AnonEngine, 0, engineBox.Items.Count - 1);
            rerollSeed.Enabled = controls && voice.AnonPreset == 7;
            preview.Checked = voice.AnonPreview;
            anonStatus.Text = AnonStatusText(voice.AnonActiveEngine, voice.AnonLatencyTenthsMs, voice.AnonGpuReady, voice.AnonPreset, voice.AnonSeed);

            // Without a running voice app there is nothing to control: only the problem and Retry show.
            switches.Visible = level.Visible = anonHeader.Visible = anonRow1.Visible = anonRow2.Visible =
                preview.Visible = anonStatus.Visible = talkingLabel.Visible = talking.Visible = controls;
            talking.BeginUpdate();
            talking.Items.Clear();
            var speakers = voice.Speaking;
            if (speakers.Count == 0) talking.Items.Add(voice.Deafened ? "(deafened)" : "(no one)");
            foreach (var s in speakers) talking.Items.Add(SpeakerText(s));
            talking.EndUpdate();
            var trouble = voice.Problem;
            problem.Visible = trouble != null;
            problem.Text = trouble?.Text ?? "";
            var retryAs = voice.Retry;
            retry.Visible = retryAs != VoiceRetry.None;
            retry.Enabled = !voice.Busy;
            retry.Text = retryAs == VoiceRetry.Reinstall ? "Reinstall and retry" : "Retry";
            leave.Text = voice.CanJoin ? "Join voice" : "Leave voice";
            leave.Visible = controls || voice.CanJoin;
        } finally { updating = false; }
    }
}
