using System.Diagnostics;

namespace DefinetlyNotUsageMonitor.Core.Providers;

/// <summary>
/// Resolves and auto-detects local Codex and Antigravity CLI executables on Windows.
/// </summary>
public static class ExecutableLocator
{
    private static readonly HashSet<string> DisallowedCodexNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chatgpt-desktop.exe",
        "chatgpt.exe",
    };

    public static string ResolveCodexExecutable(string? path)
    {
        var candidate = NormalizePath(path);
        if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
        {
            return string.Empty;
        }

        var fileName = Path.GetFileName(candidate);
        if (DisallowedCodexNames.Contains(fileName))
        {
            return string.Empty;
        }

        if (string.Equals(fileName, "codex.exe", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrEmpty(parent))
            {
                var siblingCli = Path.Combine(parent, "resources", "codex.exe");
                if (File.Exists(siblingCli))
                {
                    return siblingCli;
                }
            }
        }

        return candidate;
    }

    public static string ResolveAntigravityExecutable(string? path)
    {
        var candidate = NormalizePath(path);
        if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
        {
            return string.Empty;
        }

        return candidate;
    }

    public static string FindCodexExecutable()
    {
        var fromPath = FindExecutableOnPath("codex.exe", "codex");
        if (!string.IsNullOrEmpty(fromPath))
        {
            var resolved = ResolveCodexExecutable(fromPath);
            if (!string.IsNullOrEmpty(resolved))
            {
                return resolved;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var installLocation in QueryAppxInstallLocations("OpenAI.Codex"))
            {
                string[] relativeCandidates =
                [
                    Path.Combine("app", "resources", "codex.exe"),
                    Path.Combine("resources", "codex.exe"),
                    "codex.exe",
                ];

                foreach (var rel in relativeCandidates)
                {
                    var resolved = ResolveCodexExecutable(Path.Combine(installLocation, rel));
                    if (!string.IsNullOrEmpty(resolved))
                    {
                        return resolved;
                    }
                }
            }

            // Fallback scan of WindowsApps if AppX cmdlet is restricted.
            var windowsApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "WindowsApps");
            try
            {
                if (Directory.Exists(windowsApps))
                {
                    foreach (var dir in Directory.EnumerateDirectories(windowsApps, "OpenAI.Codex_*")
                                 .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var rel in new[]
                        {
                            Path.Combine("app", "resources", "codex.exe"),
                            Path.Combine("resources", "codex.exe"),
                            "codex.exe",
                        })
                        {
                            var resolved = ResolveCodexExecutable(Path.Combine(dir, rel));
                            if (!string.IsNullOrEmpty(resolved))
                            {
                                return resolved;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore protected WindowsApps listing errors.
            }
        }

        return string.Empty;
    }

    public static string FindAntigravityExecutable()
    {
        var fromPath = FindExecutableOnPath("agy.exe", "agy");
        if (!string.IsNullOrEmpty(fromPath))
        {
            var resolved = ResolveAntigravityExecutable(fromPath);
            if (!string.IsNullOrEmpty(resolved))
            {
                return resolved;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "agy.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "antigravity", "agy.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "antigravity", "bin", "agy.exe"));
            }

            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                candidates.Add(Path.Combine(userProfile, ".antigravity", "bin", "agy.exe"));
            }

            foreach (var candidate in candidates)
            {
                var resolved = ResolveAntigravityExecutable(candidate);
                if (!string.IsNullOrEmpty(resolved))
                {
                    return resolved;
                }
            }
        }

        return string.Empty;
    }

    private static string NormalizePath(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().Trim('"');

    private static string FindExecutableOnPath(params string[] names)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return string.Empty;
        }

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(candidate))
                    {
                        var ext = Path.GetExtension(candidate);
                        if (!string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase))
                        {
                            return candidate;
                        }
                    }
                }
                catch (ArgumentException)
                {
                    // Skip malformed PATH entries.
                }
            }
        }

        return string.Empty;
    }

    private static IEnumerable<string> QueryAppxInstallLocations(string packageName)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -Command \"Get-AppxPackage -Name {packageName} | Sort-Object Version -Descending | Select-Object -ExpandProperty InstallLocation\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                },
            };

            if (!process.Start())
            {
                return [];
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(12000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return [];
            }

            return output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(Directory.Exists)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }
}
