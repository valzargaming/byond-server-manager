using System.Text.Json;

namespace Civ13.Launcher;

// Automatic Civilizationbot updates, kept in bot-autoupdate.json in the launcher data folder
// ({"enabled":true,"allow_restart":true}). Both default to true when the file is missing or unreadable,
// so existing hosts automatically update the bot whenever possible - including on bot starts/restarts
// and restarting a running bot when periodic checks find a fast-forwardable update on origin/main.
public static class BotAutoUpdate {
    public const string FileName = "bot-autoupdate.json";

    public sealed record Settings(bool Enabled, bool AllowRestart) {
        public static Settings Default { get; } = new(true, true);
    }

    public static Settings Load(string root) {
        try {
            var path = Path.Combine(root, FileName);
            if (!File.Exists(path)) return Settings.Default;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object) return Settings.Default;
            var enabled = !json.TryGetProperty("enabled", out var e) || e.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                ? Settings.Default.Enabled
                : e.GetBoolean();
            var allowRestart = !json.TryGetProperty("allow_restart", out var r) || r.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                ? Settings.Default.AllowRestart
                : r.GetBoolean();
            return new Settings(enabled, allowRestart);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            return Settings.Default;
        }
    }

    public static void Save(string root, Settings settings) {
        Directory.CreateDirectory(root);
        Updater.AtomicText(Path.Combine(root, FileName),
            JsonSerializer.Serialize(new { enabled = settings.Enabled, allow_restart = settings.AllowRestart }));
    }

    // Before starting or restarting a stopped bot: update whenever auto-updates are enabled.
    public static bool ShouldUpdateBeforeStart(Settings settings, BotStatus? status) =>
        settings.Enabled && (status is null || status is { Running: false, StopPending: false });

    // Periodic background check: update only when check-update confirmed a fast-forwardable update (CanUpdate),
    // no stop is pending, and either the bot is stopped or restarting a running bot is allowed.
    public static bool ShouldApplyBackgroundUpdate(Settings settings, UpdateCheck? check, BotStatus? status) =>
        settings.Enabled
        && check is { Ok: true, HasUpdate: true, CanUpdate: true }
        && status is { Ok: true, StopPending: false }
        && (!status.Running || settings.AllowRestart);
}
