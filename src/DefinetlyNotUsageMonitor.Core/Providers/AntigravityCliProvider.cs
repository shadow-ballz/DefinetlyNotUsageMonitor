using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DefinetlyNotUsageMonitor.Core.Models;

namespace DefinetlyNotUsageMonitor.Core.Providers;

/// <summary>
/// Reads Antigravity CLI (`agy.exe usage --json`) quota groups for Gemini and Claude &amp; GPT.
/// </summary>
public sealed class AntigravityCliProvider : IUsageProvider
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(25);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public IReadOnlyList<ProviderDescriptor> SupportedProviders { get; } =
    [
        ProviderCatalog.Gemini,
        ProviderCatalog.AntigravityThirdParty,
    ];

    public string? ExecutablePath { get; private set; }
    public bool IsConfigured => !string.IsNullOrEmpty(ExecutablePath);

    public void SetExecutablePath(string? path)
    {
        ExecutablePath = string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : ExecutableLocator.ResolveAntigravityExecutable(path);
    }

    public async Task<IReadOnlyDictionary<string, UsageSnapshot>> FetchAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (string.IsNullOrEmpty(ExecutablePath))
            {
                throw new InvalidOperationException("Antigravity CLI (agy.exe) was not found. Use Auto-Detect or Browse.");
            }

            var (exitCode, stdout) = await RunUsageCommandAsync(ExecutablePath, ct);
            if (exitCode != 0 && string.IsNullOrWhiteSpace(stdout))
            {
                throw new InvalidOperationException($"Antigravity CLI exited with code {exitCode}. Check your agy login.");
            }

            return ParseUsagePayload(stdout, DateTimeOffset.UtcNow);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<(int ExitCode, string Stdout)> RunUsageCommandAsync(string executable, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var conptyResult = await ConPtyRunner.RunAsync(executable, ["usage", "--json"], CommandTimeout, ct);
                return (conptyResult.ExitCode, conptyResult.Stdout);
            }
            catch (Win32Exception)
            {
                // Fall back to standard redirected hidden process if ConPTY is unavailable.
            }
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = "usage --json",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            },
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start agy.exe.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CommandTimeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Antigravity CLI timed out after {CommandTimeout.TotalSeconds:0} s.");
        }

        var stdout = await stdoutTask;
        _ = await stderrTask;
        return (process.ExitCode, stdout);
    }

    public static IReadOnlyDictionary<string, UsageSnapshot> ParseUsagePayload(string rawOutput, DateTimeOffset now)
    {
        using var doc = ParseJsonObject(rawOutput);
        var root = doc.RootElement;

        if (root.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
        {
            var status = statusProp.GetString();
            if (!string.Equals(status, "SUCCESS", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Antigravity usage read failed. Check your agy login.");
            }
        }

        if (!root.TryGetProperty("command", out var cmd) ||
            cmd.ValueKind != JsonValueKind.Object ||
            !cmd.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("groups", out var groups) ||
            groups.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("Invalid Antigravity usage response.");
        }

        var results = new Dictionary<string, UsageSnapshot>(StringComparer.Ordinal);
        foreach (var (selector, descriptor) in new[]
        {
            ("gemini", ProviderCatalog.Gemini),
            ("3p", ProviderCatalog.AntigravityThirdParty),
        })
        {
            if (TryMatchGroup(groups, selector, out var groupElem))
            {
                results[descriptor.Id] = BuildSnapshot(groupElem, descriptor, now);
            }
        }

        if (results.Count == 0)
        {
            throw new FormatException("No Antigravity quota groups were found.");
        }

        return results;
    }

    private static JsonDocument ParseJsonObject(string rawOutput)
    {
        var trimmed = (rawOutput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new InvalidOperationException("Antigravity CLI returned no output. Check your agy sign-in.");
        }

        try
        {
            var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc;
            }
            doc.Dispose();
        }
        catch (JsonException)
        {
            // Fall through to line-by-line scan (in case ConPTY emitted escape/prefix lines).
        }

        foreach (var rawLine in trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
            {
                continue;
            }

            try
            {
                var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return doc;
                }
                doc.Dispose();
            }
            catch (JsonException)
            {
                // Keep scanning.
            }
        }

        throw new FormatException("Antigravity CLI returned invalid JSON output.");
    }

    private static bool TryMatchGroup(JsonElement groups, string selector, out JsonElement matched)
    {
        var key = selector.Trim().ToLowerInvariant();
        foreach (var entry in groups.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = entry.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? (nameProp.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;

            var bucketIds = new List<string>();
            if (entry.TryGetProperty("buckets", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in buckets.EnumerateArray())
                {
                    if (b.ValueKind == JsonValueKind.Object &&
                        b.TryGetProperty("id", out var idProp) &&
                        idProp.ValueKind == JsonValueKind.String)
                    {
                        bucketIds.Add((idProp.GetString() ?? string.Empty).Trim().ToLowerInvariant());
                    }
                }
            }

            if (name == key)
            {
                matched = entry;
                return true;
            }

            if (key == "gemini" &&
                (name.Contains("gemini", StringComparison.Ordinal) ||
                 bucketIds.Any(id => id.StartsWith("gemini", StringComparison.Ordinal))))
            {
                matched = entry;
                return true;
            }

            if (key == "3p" &&
                (name.Contains("claude", StringComparison.Ordinal) ||
                 name.Contains("gpt", StringComparison.Ordinal) ||
                 bucketIds.Any(id => id.StartsWith("3p", StringComparison.Ordinal))))
            {
                matched = entry;
                return true;
            }
        }

        matched = default;
        return false;
    }

    private static UsageSnapshot BuildSnapshot(JsonElement groupElem, ProviderDescriptor descriptor, DateTimeOffset now)
    {
        var bucketName = descriptor.DisplayName;
        if (groupElem.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
        {
            var rawName = nameProp.GetString();
            if (!string.IsNullOrWhiteSpace(rawName))
            {
                bucketName = rawName;
            }
        }

        JsonElement buckets = default;
        var hasBuckets = groupElem.TryGetProperty("buckets", out buckets) && buckets.ValueKind == JsonValueKind.Array;

        QuotaWindow? primary = hasBuckets ? ExtractWindow(buckets, "5h", 300) : null;
        QuotaWindow? secondary = hasBuckets ? ExtractWindow(buckets, "weekly", 10080) : null;

        return new UsageSnapshot(
            descriptor.Id,
            descriptor.ShortTag,
            bucketName,
            now,
            primary,
            secondary);
    }

    private static QuotaWindow? ExtractWindow(JsonElement buckets, string windowKind, int defaultMinutes)
    {
        foreach (var bucket in buckets.EnumerateArray())
        {
            if (bucket.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var kind = bucket.TryGetProperty("window", out var wProp) && wProp.ValueKind == JsonValueKind.String
                ? (wProp.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;

            if (kind != windowKind)
            {
                continue;
            }

            if (!bucket.TryGetProperty("remaining_fraction", out var remProp) ||
                remProp.ValueKind != JsonValueKind.Number ||
                !remProp.TryGetDouble(out var remainingFraction) ||
                !double.IsFinite(remainingFraction))
            {
                return null;
            }

            remainingFraction = Math.Clamp(remainingFraction, 0.0, 1.0);
            int usedPercent = Math.Clamp((int)Math.Round((1.0 - remainingFraction) * 100.0, MidpointRounding.ToEven), 0, 100);

            DateTimeOffset? resetAt = null;
            if (bucket.TryGetProperty("reset_time", out var resetProp) &&
                resetProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(
                    resetProp.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedReset))
            {
                resetAt = parsedReset;
            }

            return new QuotaWindow(usedPercent, defaultMinutes, resetAt);
        }

        return null;
    }
}
