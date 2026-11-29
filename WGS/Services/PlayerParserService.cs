using System.Text.Json;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Services;

/// <summary>
/// Parsii RCON-vastauksen strukturoiduiksi OnlinePlayer-olioiksi.
/// Kukin pelimoottori tuottaa oman formaatin — jokainen tarvitsee oman parserin.
/// </summary>
public static class PlayerParserService
{
    // ── Source Engine: "status"-komento ──────────────────────────────────────
    // Rivi: #  2 "PlayerName"  STEAM_0:1:12345678  00:14:22  42  0  active  ...
    // tai:  #  2 "PlayerName"  [U:1:12345678]       00:14:22  42  ...
    private static readonly Regex SourceStatusLine = new(
        @"^#\s+\d+\s+""(?<name>[^""]+)""\s+(?<steam>\S+)\s+(?<time>\d+:\d+:\d+)\s+(?<ping>\d+)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    public static List<OnlinePlayer> ParseSourceStatus(string response)
    {
        var result = new List<OnlinePlayer>();
        foreach (Match m in SourceStatusLine.Matches(response))
        {
            result.Add(new OnlinePlayer
            {
                Name             = m.Groups["name"].Value,
                SteamId          = m.Groups["steam"].Value,
                Ping             = int.TryParse(m.Groups["ping"].Value, out var p) ? p : 0,
                ConnectedSeconds = ParseHms(m.Groups["time"].Value),
            });
        }
        return result;
    }

    // ── Rust: "playerlist"-komento ────────────────────────────────────────────
    // JSON: [{"SteamID":"765...","OwnerSteamID":"0","DisplayName":"X","Ping":45,...,"ConnectedSeconds":120,...}, ...]
    public static List<OnlinePlayer> ParseRustPlayerList(string response)
    {
        var result = new List<OnlinePlayer>();
        try
        {
            var start = response.IndexOf('[');
            var end = response.LastIndexOf(']');
            if (start < 0 || end <= start) return result;
            using var json = JsonDocument.Parse(response[start..(end + 1)]);
            foreach (var player in json.RootElement.EnumerateArray())
            {
                if (player.ValueKind != JsonValueKind.Object) continue;
                string Text(string name) => player.TryGetProperty(name, out var v)
                    ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText() : "";
                int Number(string name) => double.TryParse(Text(name), System.Globalization.CultureInfo.InvariantCulture, out var n) ? (int)n : 0;
                var steamId = Text("SteamID");
                if (steamId.Length == 0) continue;
                result.Add(new OnlinePlayer
                {
                    Name             = Text("DisplayName"),
                    SteamId          = steamId,
                    Ping             = Number("Ping"),
                    ConnectedSeconds = Number("ConnectedSeconds"),
                });
            }
        }
        catch (JsonException) { }
        return result;
    }

    // ── Minecraft: "list"-komento ─────────────────────────────────────────────
    // "There are 2 of a max of 20 players online: Player1, Player2"
    public static List<OnlinePlayer> ParseMinecraftList(string response)
    {
        var result = new List<OnlinePlayer>();
        var m = Regex.Match(response, @"players online:\s*(.+)$", RegexOptions.Multiline);
        if (!m.Success) return result;
        foreach (var name in m.Groups[1].Value.Split(','))
        {
            var trimmed = name.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                result.Add(new OnlinePlayer { Name = trimmed });
        }
        return result;
    }

    // ── ARK: "ListPlayers"-komento ────────────────────────────────────────────
    // "0. PlayerName, SteamID\n1. ..."
    private static readonly Regex ArkLine = new(
        @"^\d+\.\s+(?<name>.+?),\s+(?<steam>\d+)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    public static List<OnlinePlayer> ParseArkPlayers(string response)
    {
        var result = new List<OnlinePlayer>();
        foreach (Match m in ArkLine.Matches(response))
            result.Add(new OnlinePlayer
            {
                Name    = m.Groups["name"].Value.Trim(),
                SteamId = m.Groups["steam"].Value,
            });
        return result;
    }

    // ── Unreal (Mordhau/KF2): "PlayerList"-komento ───────────────────────────
    // "ID: 0 | SteamID: 76561198... | Name: PlayerName | Ping: 45"
    private static readonly Regex UnrealLine = new(
        @"SteamID:\s*(?<steam>\S+).*?Name:\s*(?<name>[^|]+).*?Ping:\s*(?<ping>\d+)",
        RegexOptions.Compiled | RegexOptions.Singleline);

    public static List<OnlinePlayer> ParseUnrealPlayers(string response)
    {
        var result = new List<OnlinePlayer>();
        foreach (Match m in Regex.Matches(response,
            @"ID:\s*\d+\s*\|[^\n]+", RegexOptions.Multiline))
        {
            var line = m.Value;
            var name  = Regex.Match(line, @"Name:\s*([^|]+)").Groups[1].Value.Trim();
            var steam = Regex.Match(line, @"SteamID:\s*(\S+)").Groups[1].Value;
            var ping  = int.TryParse(Regex.Match(line, @"Ping:\s*(\d+)").Groups[1].Value, out var p) ? p : 0;
            if (!string.IsNullOrEmpty(name))
                result.Add(new OnlinePlayer { Name = name, SteamId = steam, Ping = ping });
        }
        return result;
    }

    // ── BattlEye (Arma Reforger, DayZ, Arma 3): "players" command ───────────
    // Actual format (name comes BEFORE the GUID):
    //   "0   PlayerName   e26a9da4-...-fa"               (AR, no IP)
    //   "0   PlayerName   192.168.1.1:2304   43   GUID"  (DayZ/A3, with IP+ping)
    //   "0 ; PlayerName ; e26a9da4-...-fa"               (semicolon variant)
    private static readonly Regex BeGuid = new(
        @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BeIpPort = new(
        @"\s*\d+\.\d+\.\d+\.\d+(?::\d+)?\s*", RegexOptions.Compiled);

    public static List<OnlinePlayer> ParseBattlEyePlayers(string response)
    {
        var result = new List<OnlinePlayer>();
        foreach (var rawLine in response.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            // Skip header lines (don't start with a digit)
            if (!char.IsDigit(line[0])) continue;

            var guidMatch = BeGuid.Match(line);
            if (!guidMatch.Success) continue;

            var guid = guidMatch.Value;

            // AR Reforger format: "1 ; <GUID> ; <Name>"  (GUID before name)
            // DayZ/A3 format:     "0 <Name> <IP:Port> <Ping> <GUID>"  (name before GUID)
            string name;
            var afterGuid = line[(line.IndexOf(guid, StringComparison.OrdinalIgnoreCase) + guid.Length)..].Trim();
            if (afterGuid.StartsWith(";"))
            {
                // AR Reforger: name is after the GUID
                name = afterGuid.TrimStart(';').Trim();
            }
            else
            {
                // DayZ/A3: name is between the index number and the GUID
                var afterNum = Regex.Replace(line, @"^\d+[\s;]+", "");
                var beforeGuid = afterNum[..afterNum.IndexOf(guid, StringComparison.OrdinalIgnoreCase)];
                name = BeIpPort.Replace(beforeGuid, " ").Trim();
                name = Regex.Replace(name, @"\s+\d+\s*$", "").Trim();  // trailing ping
                name = Regex.Replace(name, @"\s*\(-\)\s*$", "").Trim();
                name = Regex.Replace(name, @"[\s;]+$", "").Trim();
            }

            if (!string.IsNullOrWhiteSpace(name))
                result.Add(new OnlinePlayer { Name = name, SteamId = guid });
        }
        return result;
    }

    // ── Dispatch: choose parser by engine family ──────────────────────────────
    public static List<OnlinePlayer> Parse(string engineFamily, string response)
    {
        if (string.IsNullOrWhiteSpace(response)) return [];
        return engineFamily.ToLowerInvariant() switch
        {
            "source"    => ParseSourceStatus(response),
            "rust"      => ParseRustPlayerList(response),
            "minecraft" => ParseMinecraftList(response),
            "ark"       => ParseArkPlayers(response),
            "unreal"    => ParseUnrealPlayers(response),
            "battleye"  => ParseBattlEyePlayers(response),
            _           => ParseGeneric(response),
        };
    }

    // ── Generinen fallback: yksi nimi per rivi ────────────────────────────────
    public static List<OnlinePlayer> ParseGeneric(string response)
    {
        var result = new List<OnlinePlayer>();
        foreach (var line in response.Split('\n'))
        {
            var trimmed = line.Trim().TrimStart('#').Trim();
            if (trimmed.Length < 2 || trimmed.StartsWith("Players") ||
                trimmed.StartsWith("There are") || trimmed.All(c => c == '-'))
                continue;
            result.Add(new OnlinePlayer { Name = trimmed });
        }
        return result;
    }

    // ── Apumetodi: "HH:MM:SS" → sekunnit ────────────────────────────────────
    private static int ParseHms(string hms)
    {
        var parts = hms.Split(':');
        if (parts.Length != 3) return 0;
        return int.Parse(parts[0]) * 3600 + int.Parse(parts[1]) * 60 + int.Parse(parts[2]);
    }
}
