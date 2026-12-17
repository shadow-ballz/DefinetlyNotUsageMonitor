using System.Diagnostics;
using System.Text.Json;
using DefinetlyNotUsageMonitor.Core.Models;

namespace DefinetlyNotUsageMonitor.Core.Providers;

/// <summary>
/// Reads OpenAI Codex CLI rate limits over JSON-RPC via `codex.exe app-server`.
/// </summary>
public sealed class CodexCliProvider : IUsageProvider, IAsyncDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private int _serial;

    public IReadOnlyList<ProviderDescriptor> SupportedProviders { get; } = [ProviderCatalog.Codex];

    public string? ExecutablePath { get; private set; }
    public bool IsConfigured => !string.IsNullOrEmpty(ExecutablePath);

    public void SetExecutablePath(string? path)
    {
        var resolved = string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : ExecutableLocator.ResolveCodexExecutable(path);

        if (!string.Equals(ExecutablePath, resolved, StringComparison.OrdinalIgnoreCase))
        {
            ExecutablePath = resolved;
            ResetProcess();
        }
    }

    public async Task<IReadOnlyDictionary<string, UsageSnapshot>> FetchAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (string.IsNullOrEmpty(ExecutablePath))
            {
                throw new InvalidOperationException("Codex CLI (codex.exe) was not found. Use Auto-Detect or Browse.");
            }

            try
            {
                await EnsureConnectedAsync(ct);
                using var resultDoc = await CallAsync("account/rateLimits/read", new { }, CallTimeout, ct);
                var snapshot = ParseRateLimits(resultDoc.RootElement, bucket: null, DateTimeOffset.UtcNow);
                return new Dictionary<string, UsageSnapshot>
                {
                    [ProviderCatalog.Codex.Id] = snapshot,
                };
            }
            catch
            {
                ResetProcess();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StartBrowserLoginAsync(Action<Uri> openBrowser, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(openBrowser);

        await _gate.WaitAsync(ct);
        try
        {
            if (string.IsNullOrEmpty(ExecutablePath))
            {
                throw new InvalidOperationException("Codex CLI (codex.exe) was not found. Use Auto-Detect or Browse.");
            }

            ResetProcess();
            await EnsureConnectedAsync(ct);
            try
            {
                using var loginDoc = await CallAsync("account/login/start", new { type = "chatgpt" }, CallTimeout, ct);
                var root = loginDoc.RootElement;
                var authUrl = root.TryGetProperty("authUrl", out var urlProp) ? urlProp.GetString() : null;
                var loginId = root.TryGetProperty("loginId", out var idProp) ? idProp.GetString() : null;

                if (!IsOfficialOpenAiLoginUrl(authUrl, out var uri))
                {
                    throw new InvalidOperationException("Codex returned an unsupported sign-in URL.");
                }

                if (string.IsNullOrWhiteSpace(loginId))
                {
                    throw new InvalidOperationException("Codex did not return a loginId.");
                }

                openBrowser(uri);
                await WaitForLoginCompletedAsync(loginId, ct);
            }
            finally
            {
                ResetProcess();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public static bool IsOfficialOpenAiLoginUrl(string? rawUrl, out Uri uri)
    {
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed) &&
            string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            var host = parsed.Host;
            if (string.Equals(host, "auth.openai.com", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, "chatgpt.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".openai.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".chatgpt.com", StringComparison.OrdinalIgnoreCase))
            {
                uri = parsed;
                return true;
            }
        }

        uri = null!;
        return false;
    }

    public static UsageSnapshot ParseRateLimits(JsonElement result, string? bucket, DateTimeOffset now)
    {
        JsonElement limits = default;
        string? resolvedBucket = null;

        if (result.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object)
        {
            if (!string.IsNullOrWhiteSpace(bucket))
            {
                if (!byId.TryGetProperty(bucket, out limits) || limits.ValueKind != JsonValueKind.Object)
                {
                    var available = string.Join(", ", byId.EnumerateObject().Select(p => p.Name));
                    throw new FormatException($"Selected quota bucket '{bucket}' was not found. Available: {available}");
                }
                resolvedBucket = bucket;
            }
            else if (byId.TryGetProperty("codex", out var codexLimits) && codexLimits.ValueKind == JsonValueKind.Object)
            {
                limits = codexLimits;
                resolvedBucket = "codex";
            }
        }

        if (limits.ValueKind != JsonValueKind.Object &&
            result.TryGetProperty("rateLimits", out var fallbackLimits) &&
            fallbackLimits.ValueKind == JsonValueKind.Object)
        {
            limits = fallbackLimits;
        }

        if (limits.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("No quota data returned. Verify that you are signed in with a ChatGPT Codex account.");
        }

        var bucketLabel = resolvedBucket ?? "codex";
        if (limits.TryGetProperty("limitId", out var limitIdProp) && limitIdProp.ValueKind == JsonValueKind.String)
        {
            var idValue = limitIdProp.GetString();
            if (!string.IsNullOrWhiteSpace(idValue))
            {
                bucketLabel = idValue;
            }
        }

        QuotaWindow? primary = limits.TryGetProperty("primary", out var pElem) ? ParseWindow(pElem) : null;
        QuotaWindow? secondary = limits.TryGetProperty("secondary", out var sElem) ? ParseWindow(sElem) : null;

        return new UsageSnapshot(
            ProviderCatalog.Codex.Id,
            ProviderCatalog.Codex.ShortTag,
            bucketLabel,
            now,
            primary,
            secondary);
    }

    private static QuotaWindow? ParseWindow(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryGetFiniteDouble(element, "usedPercent", out var used) ||
            !TryGetFiniteDouble(element, "windowDurationMins", out var duration) ||
            !TryGetFiniteDouble(element, "resetsAt", out var resetEpoch))
        {
            return null;
        }

        var clampedUsed = Math.Clamp((int)Math.Round(used, MidpointRounding.ToEven), 0, 100);
        var clampedMinutes = Math.Clamp((int)duration, 0, 43200);
        var resetTime = DateTimeOffset.FromUnixTimeSeconds((long)resetEpoch);

        return new QuotaWindow(clampedUsed, clampedMinutes, resetTime);
    }

    private static bool TryGetFiniteDouble(JsonElement parent, string propertyName, out double value)
    {
        value = 0;
        if (!parent.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        return prop.TryGetDouble(out value) && double.IsFinite(value);
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_process is { HasExited: false })
        {
            return;
        }

        ResetProcess();
        var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ExecutablePath!,
                Arguments = "app-server",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            },
        };

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Failed to start codex.exe app-server.");
        }

        _process = proc;
        _serial = 0;

        using var initDoc = await CallAsync(
            "initialize",
            new { clientInfo = new { name = "DefinetlyNotUsageMonitor", version = "0.1.0" } },
            CallTimeout,
            ct);

        await SendJsonLineAsync(new { method = "initialized", @params = new { } }, ct);
    }

    private async Task SendJsonLineAsync(object payload, CancellationToken ct)
    {
        var proc = _process ?? throw new InvalidOperationException("Codex app-server is not running.");
        var line = JsonSerializer.Serialize(payload);
        await proc.StandardInput.WriteLineAsync(line.AsMemory(), ct);
        await proc.StandardInput.FlushAsync(ct);
    }

    private async Task<JsonDocument> CallAsync(string method, object parameters, TimeSpan timeout, CancellationToken ct)
    {
        var requestId = Interlocked.Increment(ref _serial);
        await SendJsonLineAsync(new { id = requestId, method, @params = parameters }, ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        while (true)
        {
            var doc = await ReadJsonObjectAsync("Codex app-server exited unexpectedly.", timeoutCts.Token);
            var root = doc.RootElement;

            if (!root.TryGetProperty("id", out var idProp) ||
                idProp.ValueKind != JsonValueKind.Number ||
                !idProp.TryGetInt32(out var msgId) ||
                msgId != requestId)
            {
                if (root.TryGetProperty("id", out var foreignId) && root.TryGetProperty("method", out _))
                {
                    await SendJsonLineAsync(
                        new
                        {
                            id = JsonSerializer.Deserialize<object>(foreignId.GetRawText()),
                            error = new { code = -32601, message = "Unsupported" },
                        },
                        timeoutCts.Token);
                }

                doc.Dispose();
                continue;
            }

            if (root.TryGetProperty("error", out var errorElem))
            {
                var code = errorElem.TryGetProperty("code", out var codeProp) ? codeProp.ToString() : "unknown";
                doc.Dispose();
                throw new InvalidOperationException($"Codex API error ({code}). Check your sign-in status.");
            }

            if (root.TryGetProperty("result", out var resultElem))
            {
                var cloned = JsonDocument.Parse(resultElem.GetRawText());
                doc.Dispose();
                return cloned;
            }

            doc.Dispose();
            return JsonDocument.Parse("{}");
        }
    }

    private async Task WaitForLoginCompletedAsync(string loginId, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(LoginTimeout);

        while (true)
        {
            using var doc = await ReadJsonObjectAsync("Codex sign-in process exited.", timeoutCts.Token);
            var root = doc.RootElement;
            if (root.TryGetProperty("method", out var methodProp) &&
                string.Equals(methodProp.GetString(), "account/login/completed", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("params", out var p) &&
                    p.TryGetProperty("loginId", out var idProp) &&
                    string.Equals(idProp.GetString(), loginId, StringComparison.Ordinal))
                {
                    var success = p.TryGetProperty("success", out var okProp) && okProp.ValueKind == JsonValueKind.True;
                    if (!success)
                    {
                        throw new InvalidOperationException("Codex sign-in did not complete.");
                    }
                    return;
                }
            }
        }
    }

    private async Task<JsonDocument> ReadJsonObjectAsync(string eofMessage, CancellationToken ct)
    {
        var proc = _process ?? throw new InvalidOperationException(eofMessage);
        int nonJsonCount = 0;

        while (true)
        {
            var line = await proc.StandardOutput.ReadLineAsync(ct);
            if (line is null)
            {
                if (nonJsonCount > 0)
                {
                    throw new InvalidOperationException(
                        "Selected executable did not respond with Codex JSON-RPC. Use Auto-Detect or select codex.exe.");
                }
                throw new InvalidOperationException(eofMessage);
            }

            if (string.IsNullOrWhiteSpace(line))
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
                // Ignore non-JSON banner lines up to a threshold.
            }

            nonJsonCount++;
            if (nonJsonCount >= 50)
            {
                throw new InvalidOperationException(
                    "Selected executable is not speaking Codex JSON-RPC. Use Auto-Detect or select codex.exe.");
            }
        }
    }

    private void ResetProcess()
    {
        var proc = _process;
        _process = null;
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                try { proc.StandardInput.Close(); } catch { }
                if (!proc.WaitForExit(1500))
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
        finally
        {
            proc.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        ResetProcess();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
