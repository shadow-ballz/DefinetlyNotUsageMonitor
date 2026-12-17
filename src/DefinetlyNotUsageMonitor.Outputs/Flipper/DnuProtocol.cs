using System.Text;
using DefinetlyNotUsageMonitor.Core.Models;

namespace DefinetlyNotUsageMonitor.Outputs.Flipper;

public enum DnuInboundCommand
{
    Unknown = 0,
    Hello,
    Refresh,
    NextProvider,
    PrevProvider,
}

/// <summary>
/// Clean-room DNU 1 wire protocol encoder/decoder for DefinetlyNotUsageMonitor ↔ Flipper Zero.
/// </summary>
public static class DnuProtocol
{
    public const string HelloPrefix = "DNU 1";
    public static readonly byte[] PingFrame = "PING\n"u8.ToArray();

    public static string SanitizeTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return "USAGE";
        }

        var sb = new StringBuilder(10);
        foreach (var raw in tag.Trim().ToUpperInvariant())
        {
            if (sb.Length >= 10)
            {
                break;
            }

            if ((raw >= 'A' && raw <= 'Z') || (raw >= '0' && raw <= '9') || raw == '-' || raw == '_')
            {
                sb.Append(raw);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "USAGE";
    }

    public static byte[] EncodeDataFrame(UsageSnapshot snapshot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var tag = SanitizeTag(snapshot.ShortTag);
        var (u1, r1, m1) = EncodeWindow(snapshot.PrimaryWindow, now);
        var (u2, r2, m2) = EncodeWindow(snapshot.SecondaryWindow, now);

        var line = $"DATA {tag} {u1} {r1} {m1} {u2} {r2} {m2}\n";
        return Encoding.ASCII.GetBytes(line);
    }

    public static byte[] EncodeErrorFrame(string? tag)
    {
        var line = $"ERR {SanitizeTag(tag)}\n";
        return Encoding.ASCII.GetBytes(line);
    }

    public static IReadOnlyList<byte[]> ChunkForBle(ReadOnlySpan<byte> payload, int maxChunkSize = 20)
    {
        if (maxChunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkSize));
        }

        if (payload.IsEmpty)
        {
            return [];
        }

        var chunks = new List<byte[]>((payload.Length + maxChunkSize - 1) / maxChunkSize);
        for (int offset = 0; offset < payload.Length; offset += maxChunkSize)
        {
            int count = Math.Min(maxChunkSize, payload.Length - offset);
            chunks.Add(payload.Slice(offset, count).ToArray());
        }

        return chunks;
    }

    public static bool TryParseInboundLine(string? line, out DnuInboundCommand command)
    {
        command = DnuInboundCommand.Unknown;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.Trim();
        if (trimmed.StartsWith(HelloPrefix, StringComparison.Ordinal))
        {
            command = DnuInboundCommand.Hello;
            return true;
        }

        switch (trimmed)
        {
            case "SYNC":
                command = DnuInboundCommand.Refresh;
                return true;
            case "NEXT":
                command = DnuInboundCommand.NextProvider;
                return true;
            case "PREV":
                command = DnuInboundCommand.PrevProvider;
                return true;
            default:
                return false;
        }
    }

    private static (int Used, long ResetSeconds, int Minutes) EncodeWindow(QuotaWindow? window, DateTimeOffset now)
    {
        if (window is null)
        {
            return (-1, 0, 0);
        }

        int used = Math.Clamp(window.UsedPercent, 0, 100);
        int minutes = Math.Clamp(window.DurationMinutes, 0, 43200);
        if (window.ResetsAtUtc is null)
        {
            return (used, -1, minutes);
        }

        long deltaSeconds = (long)(window.ResetsAtUtc.Value - now).TotalSeconds;
        long resetSeconds = Math.Clamp(deltaSeconds, 0, 2_592_000);
        return (used, resetSeconds, minutes);
    }
}
