using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

/// <summary>One reading of how fast the server simulates: ticks per second (Minecraft), server FPS (Source, Rust,
/// Palworld) or average tick rate (Satisfactory). <see cref="Target"/> is only set when the game itself says what the
/// value should be (Minecraft's target tick rate), so WGS never guesses what is "good" for a game.</summary>
public sealed record TickRate(double Value, string Unit, double? Target = null, string? Detail = null)
{
    public string Text => $"{Value.ToString(Value >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture)} {Unit}";

    /// <summary>"ok" / "low" / "bad" when a target is known, otherwise "".</summary>
    public string Health => Target is > 0 ? (Value >= Target * 0.9 ? "ok" : Value >= Target * 0.75 ? "low" : "bad") : "";
}

/// <summary>Games that report their tick rate through their own HTTP API (no RCON needed). Called through the
/// server backend so it also works when WGS runs as a Windows service.</summary>
public interface ITickRateApiPlugin
{
    Task<TickRate?> GetTickRateAsync(GameServer server);
}

/// <summary>Parsers for console/RCON replies. Every format here is taken from the game's own text (language file,
/// documentation or reference implementations) - see the comments on each.</summary>
public static class TickRateParsers
{
    private static readonly Regex McAverage = new(@"Average time per tick:\s*([0-9]+(?:[.,][0-9]+)?)\s*ms", RegexOptions.Compiled);
    private static readonly Regex McTarget  = new(@"Target tick rate:\s*([0-9]+(?:[.,][0-9]+)?)\s*per second", RegexOptions.Compiled);
    private static readonly Regex McColour  = new("§.", RegexOptions.Compiled);

    private static double? Num(string s)
        => double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Minecraft 1.20.3+ "/tick query" (lang keys commands.tick.query.rate.running / .sprinting):
    /// "Target tick rate: %s per second.\nAverage time per tick: %sms (Target: %sms)". TPS = min(target, 1000 / mspt).</summary>
    public static TickRate? MinecraftTickQuery(string reply)
    {
        reply = McColour.Replace(reply, "");
        var avg = McAverage.Match(reply);
        if (!avg.Success || Num(avg.Groups[1].Value) is not { } mspt) return null;
        var target = McTarget.Match(reply) is { Success: true } t && Num(t.Groups[1].Value) is { } tv && tv > 0 ? tv : 20.0;
        var tps = mspt > 0 ? Math.Min(target, 1000.0 / mspt) : target;
        return new TickRate(Math.Round(tps, 1), "TPS", target, $"{mspt.ToString("0.0", CultureInfo.InvariantCulture)} ms per tick");
    }

    /// <summary>Paper / Spigot "/tps": "TPS from last 1m, 5m, 15m: 20.0, 19.98, 19.95" (colour codes, "*" when capped).</summary>
    public static TickRate? MinecraftTps(string reply)
    {
        reply = McColour.Replace(reply, "");
        var i = reply.IndexOf("TPS from last", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var colon = reply.IndexOf(':', i);
        if (colon < 0) return null;
        var values = reply[(colon + 1)..].Split('\n')[0].Split(", ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (values.Length == 0 || Num(values[0].TrimStart('*')) is not { } tps) return null;
        return new TickRate(Math.Min(tps, 20.0), "TPS", 20.0, "average of the last minute");
    }

    /// <summary>Source / GoldSrc "stats": a header row containing "FPS" and a value row under it (column layout differs
    /// between games, so the FPS column is found by its header).</summary>
    public static TickRate? SourceStats(string reply)
    {
        var lines = reply.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i + 1 < lines.Length; i++)
        {
            var head = lines[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var col = Array.FindIndex(head, h => h.Equals("FPS", StringComparison.OrdinalIgnoreCase));
            if (col < 0) continue;
            var row = lines[i + 1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (row.Length == head.Length)
            {
                if (Num(row[col]) is { } fps) return new TickRate(fps, "FPS");
                continue;
            }
            // Header words with spaces in them: take the value that sits under "FPS" in the row.
            var at = lines[i].IndexOf("FPS", StringComparison.OrdinalIgnoreCase);
            foreach (Match m in Regex.Matches(lines[i + 1], @"\S+"))
                if (m.Index <= at + 2 && m.Index + m.Length >= at && Num(m.Value) is { } v) return new TickRate(v, "FPS");
        }
        return null;
    }

    /// <summary>Rust WebRCON "serverinfo": JSON with "Framerate" (also Players, EntityCount, Memory...).</summary>
    public static TickRate? RustServerInfo(string reply)
    {
        try
        {
            var start = reply.IndexOf('{');
            if (start < 0) return null;
            using var doc = JsonDocument.Parse(reply[start..]);
            if (!doc.RootElement.TryGetProperty("Framerate", out var f) || !f.TryGetDouble(out var fps)) return null;
            var entities = doc.RootElement.TryGetProperty("EntityCount", out var e) && e.TryGetInt32(out var n) ? $"{n} entities" : null;
            return new TickRate(fps, "FPS", null, entities);
        }
        catch (JsonException) { return null; }
    }

    private static readonly Regex SevenDaysLine = new(@"\bTime: [0-9.,]+m FPS: ([0-9]+(?:[.,][0-9]+)?)(?:.*?\bPly: (\d+))(?:.*?\bZom: (\d+))?", RegexOptions.Compiled);
    // "Ply:" is required: while the world is still loading the line has no player count and an FPS in the thousands.

    /// <summary>7 Days to Die's own status line, about every 30 s: "INF Time: 12.03m FPS: 19.92 Heap: ... Ply: 0 Zom: 3 ...".</summary>
    public static TickRate? SevenDaysLog(string line)
    {
        var m = SevenDaysLine.Match(line);
        if (!m.Success || !TryNumber(m.Groups[1].Value, out var fps)) return null;
        var detail = m.Groups[2].Success ? $"{m.Groups[2].Value} players" + (m.Groups[3].Success ? $", {m.Groups[3].Value} zombies" : "") : null;
        return new TickRate(fps, "FPS", null, detail);
    }

    private static readonly Regex ReforgerLine = new(@"\bFPS: ([0-9]+(?:\.[0-9]+)?), frame time \(avg: ([0-9]+(?:\.[0-9]+)?) ms", RegexOptions.Compiled);

    /// <summary>Arma Reforger with -logStats: "DEFAULT : FPS: 60.0, frame time (avg: 16.7 ms, min: ..., max: ...), Mem: ...".</summary>
    public static TickRate? ReforgerLog(string line)
    {
        var m = ReforgerLine.Match(line);
        if (!m.Success || !TryNumber(m.Groups[1].Value, out var fps)) return null;
        return new TickRate(fps, "FPS", null, TryNumber(m.Groups[2].Value, out var ms) ? ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms per frame" : null);
    }

    private static bool TryNumber(string s, out double value) =>
        double.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
}
