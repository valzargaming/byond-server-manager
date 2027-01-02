using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Civ13.Launcher;

// Shell-free Composer dependency inspection and updates for PHP checkouts (Civilizationbot and BSM tools/mesh-node).
// Invokes [php, composer.phar, ...] directly with UseShellExecute = false so the configured PHP interpreter is always used.
public static class ComposerDependencies {
    public static readonly TimeSpan DryRunLimit = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan UpdateLimit = TimeSpan.FromMinutes(3);

    private static readonly Regex OperationLine = new(
        @"^\s*-\s*(?:Upgrading|Installing)\s+([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)\s+\(([^)\r\n]+)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public sealed record CheckResult(bool Checked, int Count, IReadOnlyList<string> Packages, string? Problem);
    public sealed record UpdateResult(bool Ok, int Count, IReadOnlyList<string> Packages, string? Problem);

    public static string? FindComposerPhar(string workingDir, string? pathEnv = null, bool? isWindows = null) {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var localPhar = Path.Combine(workingDir, "composer.phar");
        if (File.Exists(localPhar)) return Path.GetFullPath(localPhar);

        var dirs = new List<string>();
        var rawPath = pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
            var trimmed = entry.Trim().Trim('"');
            if (trimmed.Length > 0 && Path.IsPathFullyQualified(trimmed)) dirs.Add(trimmed);
        }
        if (pathEnv == null) {
            if (windows) {
                var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (!string.IsNullOrEmpty(programData))
                    dirs.Add(Path.Combine(programData, "ComposerSetup", "bin"));
            } else {
                dirs.Add("/usr/local/bin");
                dirs.Add("/usr/bin");
            }
        }

        foreach (var dir in dirs) {
            try {
                var phar = Path.Combine(dir, "composer.phar");
                if (File.Exists(phar)) return Path.GetFullPath(phar);
                var script = Path.Combine(dir, "composer");
                if (File.Exists(script) && IsPhpScript(script)) return Path.GetFullPath(script);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;
    }

    // Distinguishes a real PHP phar/script (#!/usr/bin/env php or <?php) from a POSIX #!/bin/sh wrapper on Windows.
    public static bool IsPhpScript(string path) {
        try {
            Span<byte> header = stackalloc byte[64];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = stream.Read(header);
            if (read <= 0) return false;
            var prefix = Encoding.ASCII.GetString(header[..read]);
            return prefix.StartsWith("<?php", StringComparison.Ordinal)
                || prefix.StartsWith("#!/usr/bin/env php", StringComparison.Ordinal)
                || prefix.StartsWith("#!/usr/bin/php", StringComparison.Ordinal);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    public static ProcessStartInfo Step(string php, string composerPhar, string workingDir, bool dryRun) {
        var step = new ProcessStartInfo(php) {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        step.Environment["COMPOSER_NO_INTERACTION"] = "1";
        step.Environment["COMPOSER_NO_AUDIT"] = "1";
        step.Environment["COMPOSER_DISABLE_XDEBUG_WARN"] = "1";
        step.ArgumentList.Add(composerPhar);
        step.ArgumentList.Add("update");
        step.ArgumentList.Add("--no-dev");
        step.ArgumentList.Add("--with-all-dependencies");
        step.ArgumentList.Add(dryRun ? "--dry-run" : "--optimize-autoloader");
        step.ArgumentList.Add("--no-interaction");
        step.ArgumentList.Add("--no-ansi");
        step.ArgumentList.Add("--no-progress");
        step.ArgumentList.Add("--working-dir=" + workingDir);
        return step.WithLimit(dryRun ? DryRunLimit : UpdateLimit);
    }

    // Deduplicates across Composer's "Lock file operations" and "Package operations" sections by package name.
    public static IReadOnlyList<string> ParseOperations(string output) {
        if (string.IsNullOrWhiteSpace(output)) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packages = new List<string>();
        foreach (var rawLine in output.Split('\n')) {
            var match = OperationLine.Match(rawLine.TrimEnd('\r'));
            if (!match.Success) continue;
            var name = match.Groups[1].Value;
            var detail = match.Groups[2].Value.Trim();
            if (seen.Add(name)) packages.Add($"{name} ({detail})");
        }
        return packages;
    }

    public static CheckResult Check(string php, string workingDir, Func<ProcessStartInfo, (int Exit, string Output)> run, string? composerPhar = null) {
        if (!File.Exists(Path.Combine(workingDir, "composer.json")))
            return new CheckResult(false, 0, [], "no composer.json");
        var phar = composerPhar ?? FindComposerPhar(workingDir);
        if (phar == null) return new CheckResult(false, 0, [], "Composer not found");
        if (!File.Exists(Path.Combine(workingDir, "vendor", "autoload.php")))
            return new CheckResult(true, 1, ["vendor/autoload.php (install required)"], null);
        try {
            var (exit, output) = run(Step(php, phar, workingDir, dryRun: true));
            if (exit != 0) return new CheckResult(false, 0, [], LocalBot.FailureText(exit, output));
            var packages = ParseOperations(output);
            return new CheckResult(true, packages.Count, packages, null);
        } catch (Exception e) when (e is IOException or global::System.ComponentModel.Win32Exception or InvalidOperationException or LocalHosting.StepTimedOut) {
            return new CheckResult(false, 0, [], e.Message);
        }
    }

    public static UpdateResult Update(string php, string workingDir, Func<ProcessStartInfo, (int Exit, string Output)> run, string? composerPhar = null) {
        if (!File.Exists(Path.Combine(workingDir, "composer.json")))
            return new UpdateResult(false, 0, [], "no composer.json");
        var phar = composerPhar ?? FindComposerPhar(workingDir);
        if (phar == null) return new UpdateResult(false, 0, [], "Composer not found");
        try {
            var (exit, output) = run(Step(php, phar, workingDir, dryRun: false));
            if (exit != 0) return new UpdateResult(false, 0, [], LocalBot.FailureText(exit, output));
            var packages = ParseOperations(output);
            return new UpdateResult(true, packages.Count, packages, null);
        } catch (Exception e) when (e is IOException or global::System.ComponentModel.Win32Exception or InvalidOperationException or LocalHosting.StepTimedOut) {
            return new UpdateResult(false, 0, [], e.Message);
        }
    }
}
