using System.IO;
using System.Net.Http;
using System.Text.Json;
using WGS.Models;

namespace WGS.Games;

public class MindustryPlugin : GamePluginBase
{
    private static readonly HttpClient _http = CreateHttpClient();
    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WGS-WindowsGameServer/1.0");
        return http;
    }

    public override string GameId          => "mindustry";
    public override string GameName        => "Mindustry";
    public override string Description     => "Open-source tower-defense/factory automation game with a dedicated server jar";
    public override string Category        => "Simulation";
    public override int    SteamAppId      => 0; // free, open source — server jar downloaded from GitHub releases
    public override string Executable      => "java";
    public override int    DefaultPort     => 6567;
    public override int    DefaultQueryPort => 6567;
    public override int    DefaultMaxPlayers => 32;

    // Mindustry's server jar is a single runnable file, not a zip — GetManualDownloadInfoAsync
    // always unzips its download, which would explode this jar into its class files instead of
    // leaving a runnable server.jar. A plain file download via TryCustomInstallAsync is used instead.
    public override async Task<bool> TryCustomInstallAsync(GameServer server, Action<string> log)
    {
        try
        {
            var json = await _http.GetStringAsync("https://api.github.com/repos/Anuken/Mindustry/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "unknown";
            string? url = null;
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() == "server-release.jar")
                { url = asset.GetProperty("browser_download_url").GetString(); break; }
            }
            if (url == null) { log("[Mindustry] Couldn't find server-release.jar in the latest GitHub release."); return false; }

            log($"[Mindustry] Downloading {url} ...");
            using var stream = await _http.GetStreamAsync(url);
            using var file = File.Create(Path.Combine(server.InstallPath, "server.jar"));
            await stream.CopyToAsync(file);

            server.GameSpecificSettings["installedBuild"] = tag;
            return true;
        }
        catch (Exception ex) { log($"[Mindustry] Install failed: {ex.Message}"); return false; }
    }

    // The server takes console commands as program arguments, separated by commas. Its own settings are kept in
    // config/settings.bin, so this is the way to hand it the port, name and player limit set in WGS.
    public override string BuildStartArguments(GameServer s)
    {
        static string Clean(string? v) => (v ?? "").Replace(",", " ").Replace("\"", "").Trim();
        var commands = new List<string> { $"config port {s.ServerPort}" };
        var name = Clean(s.ServerName);
        if (name.Length > 0) commands.Add($"config name {name}");
        if (s.MaxPlayers > 0) commands.Add($"playerlimit {s.MaxPlayers}");

        // "host [mapname] [mode]": without arguments it is survival on a random map, a mode needs a map name.
        var mode = S(s, "gameMode", "survival");
        var map  = Clean(S(s, "mapName", "")).Replace(' ', '_');
        if (mode is not ("sandbox" or "attack" or "pvp")) mode = "survival";
        if (map.Length == 0 && mode != "survival") map = mode == "pvp" ? "Veins" : "Glacier";
        // An owner's own startup commands ("config startCommands ...") run after these, so they decide what is hosted.
        if (!HasOwnStartCommands(s)) commands.Add(map.Length == 0 ? "host" : $"host {map} {mode}");

        return $"-jar \"{Path.Combine(s.InstallPath, "server.jar")}\" \"{string.Join(",", commands)}\"";
    }

    // The server saves a setting in config/settings.bin only once it has been set.
    private static bool HasOwnStartCommands(GameServer s)
    {
        var settings = Path.Combine(s.InstallPath, "config", "settings.bin");
        try { return File.Exists(settings) && File.ReadAllBytes(settings).AsSpan().IndexOf("startCommands"u8) >= 0; }
        catch (IOException) { return false; }
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["gameMode"] = "survival",
        ["mapName"]  = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "gameMode", Label = "Game mode", FieldType = ConfigFieldType.Dropdown, DefaultValue = "survival",
                    Options = ["survival", "sandbox", "attack", "pvp"] },
            new() { Key = "mapName", Label = "Map (empty = automatic)", FieldType = ConfigFieldType.Text, DefaultValue = "" },
        ]);
        return fields;
    }
}
