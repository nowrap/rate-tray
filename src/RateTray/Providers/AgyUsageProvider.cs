using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RateTray.Configuration;
using RateTray.Localization;
using RateTray.Model;

namespace RateTray.Providers;

/// <summary>
/// Reads Google Antigravity limits through the CLI's own <c>/usage</c> command,
/// <c>agy -p /usage --output-format json</c>. The command is answered locally from the quota
/// service — no model turn, no tokens — and returns every bucket as structured JSON under
/// <c>command.data.groups[].buckets[]</c>. Spawned per poll, like Codex: a short-lived process
/// cannot wedge, and no token has to be lifted out of the Windows credential store.
///
/// The buckets report what is <em>left</em> (<c>remaining_fraction</c>); they are turned into
/// used percent here so an Antigravity icon reads the same way as a Claude or Codex one.
/// </summary>
public sealed class AgyUsageProvider(AgyOptions options) : IUsageProvider
{
    public string Group => "Antigravity";

    /// <summary>
    /// Set once a poll may have reached the model instead of the /usage command. From then on
    /// agy is not started again until RateTray restarts: every retry would spend quota again,
    /// and a backoff only spaces the spending out.
    /// </summary>
    private string? _stopped;

    /// <summary>
    /// Enabled only where agy is installed, unless a path was configured explicitly. Default-on
    /// for a CLI most people do not have would leave every such setup with a permanent error
    /// and icon discovery that never completes.
    /// </summary>
    public bool Enabled => options.Enabled && (options.ExecutablePath is not null || ResolveExecutable() is not null);

    public async Task<ProviderResult> ReadAsync(CancellationToken ct)
    {
        if (_stopped is { } reason) return ProviderResult.Failed(Group, reason);

        var exe = ResolveExecutable();
        if (exe is null) return ProviderResult.Failed(Group, Loc.T("error.agy.notFound"));

        try
        {
            var output = await RunAsync(exe, ct).ConfigureAwait(false);
            var readings = Parse(output);
            return readings.Count == 0
                ? ProviderResult.Failed(Group, Loc.T("error.agy.noLimits"))
                : ProviderResult.Success(Group, readings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AgyNotUsageException ex)
        {
            return ProviderResult.Failed(Group, _stopped = ex.Message);
        }
        catch (TimeoutException)
        {
            // /usage answers in about two seconds; running into the deadline most likely means a
            // model turn is under way, so this stops polling as well.
            return ProviderResult.Failed(Group, _stopped = Loc.T("error.agy.timeout", options.TimeoutSeconds));
        }
        catch (Exception ex)
        {
            return ProviderResult.Failed(Group, Loc.T("error.fetchFailed", ex.Message));
        }
    }

    private async Task<string> RunAsync(string exe, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // agy asks to trust its working directory; the profile is the folder it was set up in.
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        // ArgumentList, not a joined string: "/usage" must arrive verbatim. Mangled into anything
        // else, agy sends it to the model as a prompt and spends quota answering it.
        foreach (var arg in (string[])["-p", "/usage", "--output-format", "json"]) startInfo.ArgumentList.Add(arg);

        if (options.SuppressUpdater) HoldOffUpdater(AgyHome);

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException(Loc.T("error.agy.startFailed"));
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, options.TimeoutSeconds)));

        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            // Bounded: a descendant that inherited the pipe would hold EOF back after agy exited.
            var output = await stdout.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
            {
                var diagnostics = await stderr.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token).ConfigureAwait(false);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(diagnostics) ? Loc.T("error.agy.noAnswer") : diagnostics.Trim());
            }
            return output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
        finally
        {
            TryKill(process);
        }
    }

    /// <summary>
    /// Parses the print-mode JSON. Anything but an answered <c>usage</c> command is an error —
    /// above all a model reply, which means the slash command was not recognised.
    /// </summary>
    internal static List<LimitReading> Parse(string output)
    {
        var root = Document(output) ?? throw new InvalidOperationException(Loc.T("error.agy.noAnswer"));
        var command = root["command"] as JsonObject;

        // No command block means the text went to the model: quota may already be spent.
        if (Text(command?["name"]) != "usage") throw new AgyNotUsageException(Loc.T("error.agy.notUsage"));
        if (Text(root["status"]) is { } status && status != "SUCCESS")
            throw new InvalidOperationException(Text(root["error"]) ?? status);

        var readings = new List<LimitReading>();
        if (command?["data"]?["groups"] is not JsonArray groups) return readings;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups.OfType<JsonObject>())
        {
            var groupName = ShortGroup(Text(group["name"]) ?? "");
            if (group["buckets"] is not JsonArray buckets) continue;

            foreach (var bucket in buckets.OfType<JsonObject>())
            {
                var id = Text(bucket["id"]);
                if (id is not { Length: > 0 }) continue;
                if (ReadNumber(bucket["remaining_fraction"]) is not { } remaining) continue;

                var windowName = Text(bucket["window"]);
                var window = windowName switch
                {
                    "weekly" => TimeSpan.FromDays(7),
                    "5h" => TimeSpan.FromHours(5),
                    _ => (TimeSpan?)null,
                };
                var windowText = window is { } w ? LimitReading.FormatWindow(w) : windowName ?? id;

                // Two buckets slugging to one id would leave only the first as a tray icon.
                var unique = $"agy.{Slug(id)}";
                for (var i = 2; !seen.Add(unique); i++) unique = $"agy.{Slug(id)}.{i}";

                readings.Add(new LimitReading
                {
                    Id = unique,
                    Label = groupName.Length > 0 ? Loc.T("label.agy.window", windowText, groupName) : windowText,
                    Group = "Antigravity",
                    Percent = Math.Clamp((1 - remaining) * 100, 0, 100),
                    ResetsAt = ReadReset(bucket["reset_time"]),
                    Window = window,
                });
            }
        }

        return readings
            .Select((reading, index) => reading with { Variant = index, VariantCount = readings.Count })
            .ToList();
    }

    /// <summary>
    /// The print-mode document: the whole output if it parses, otherwise the last line that
    /// carries a <c>status</c> — so log lines before or after it, JSON or not, are skipped.
    /// </summary>
    private static JsonObject? Document(string output)
    {
        foreach (var candidate in output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('{')).Reverse()
                     .Prepend(output.Trim()))
        {
            try
            {
                if (JsonNode.Parse(candidate) is JsonObject doc && doc.ContainsKey("status")) return doc;
            }
            catch (JsonException) { /* not this one */ }
        }
        return null;
    }

    /// <summary>A string field, or null when it is missing or of another type.</summary>
    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>"Gemini Models" → "Gemini": the suffix repeats on every group and eats the label column.</summary>
    private static string ShortGroup(string name)
    {
        var trimmed = name.EndsWith(" models", StringComparison.OrdinalIgnoreCase) ? name[..^7] : name;
        return trimmed.Trim();
    }

    /// <summary>An untouched bucket reports the Unix epoch as its reset — that means "none".</summary>
    private static DateTimeOffset? ReadReset(JsonNode? node) =>
        Text(node) is { } text
        && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var value)
        && value > DateTimeOffset.UnixEpoch
            ? value
            : null;

    private static double? ReadNumber(JsonNode? node)
    {
        try { return node?.GetValue<double>(); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
    }

    private string? ResolveExecutable()
    {
        if (options.ExecutablePath is { Length: > 0 } configured)
        {
            var expanded = Environment.ExpandEnvironmentVariables(configured);
            return File.Exists(expanded) ? expanded : null;
        }

        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe"),
        };

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length == 0) continue;
            try { candidates.Add(Path.Combine(dir, "agy.exe")); }
            catch (ArgumentException) { /* malformed PATH entry */ }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static readonly string AgyHome =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli");

    /// <summary>
    /// agy runs its updater when <c>last_check.timestamp</c> is older than 15 minutes, judged by
    /// the file's write time. Touching it first means the updater never starts from a poll — see
    /// <see cref="AgyOptions.SuppressUpdater"/>. Best effort: a failure only lets the window flash.
    /// </summary>
    internal static void HoldOffUpdater(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var stamp = Path.Combine(dir, "last_check.timestamp");
            if (!File.Exists(stamp)) File.Create(stamp).Dispose();
            File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Exiting between HasExited and Kill is the normal case.
        }
    }

    private static string Slug(string value) =>
        new(value.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}

/// <summary>agy answered, but not as the /usage command — the text may have gone to the model.</summary>
internal sealed class AgyNotUsageException(string message) : InvalidOperationException(message);
