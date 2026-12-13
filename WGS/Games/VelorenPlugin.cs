using System.Text.RegularExpressions;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using WGS.Models;

namespace WGS.Games;

public class VelorenPlugin : GamePluginBase
{
    private static readonly HttpClient _http = CreateHttpClient();
    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WGS-WindowsGameServer/1.0");
        return http;
    }

    public override string GameId          => "veloren";
    public override string GameName        => "Veloren";
    public override string Description     => "Open-source voxel RPG inspired by Cube World and Dwarf Fortress";
    public override string Category        => "Sandbox";
    public override int    SteamAppId      => 0; // free, open source — downloaded directly from GitLab CI release artifacts
    public override string Executable      => "veloren-server-cli.exe";
    public override int    DefaultPort     => 14004;
    public override int    DefaultQueryPort => 14004;
    public override int    DefaultMaxPlayers => 16;

    // Veloren's own recommended distribution channel is the Airshipper launcher (a GUI updater),
    // which has no "just give me a server zip" mode. This instead pulls the Windows build
    // artifact GitLab attaches to each tagged release — verified present on the current release
    // (v0.18.0) via the GitLab releases API, listed there as a CI job artifact download.
    public override async Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server)
    {
        try
        {
            var json = await _http.GetStringAsync("https://gitlab.com/api/v4/projects/10174980/releases/permalink/latest");
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "unknown";
            foreach (var link in doc.RootElement.GetProperty("assets").GetProperty("links").EnumerateArray())
            {
                var name = link.GetProperty("name").GetString() ?? "";
                if (name.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                    return (tag, link.GetProperty("direct_asset_url").GetString()!);
            }
            return null;
        }
        catch { return null; }
    }

    // The server fills in everything else with its own defaults; an existing settings.ron is left alone.
    public override Task PreStartAsync(GameServer s)
    {
        var name = string.IsNullOrWhiteSpace(s.ServerName) ? "WGS Veloren Server" : s.ServerName;
        var quoted = IniEdit.Clean(name).Replace("\\", "\\\\").Replace("\"", "\\\"");
        WriteManagedConfig(Path.Combine(s.InstallPath, "userdata", "server", "server_config", "settings.ron"),
            DefaultSettings,
            text =>
            {
                text = Regex.Replace(text, @"(?m)^(\s*server_name:\s*)""(?:[^""\\]|\\.)*""", m => m.Groups[1].Value + "\"" + quoted + "\"");
                text = Regex.Replace(text, @"(?m)^(\s*max_players:\s*)\d+", m => m.Groups[1].Value + s.MaxPlayers);
                return Regex.Replace(text, @"gameserver_protocols:\s*\[[\s\S]*?\]\s*,\s*(?=\r?\n\s*\w+:)",
                    block => Regex.Replace(block.Value, @"(address:\s*""[^""]*:)\d+("")", m => m.Groups[1].Value + s.ServerPort + m.Groups[2].Value));
            });
        return Task.CompletedTask;
    }

    // settings.ron as veloren-server-cli 0.18.0 writes it on a first start. The whole file is written, so every setting
    // (the login server among them) stays visible to the owner.
    private const string DefaultSettings =
        """
        (
            gameserver_protocols: [
                Tcp(
                    address: "[::]:14004",
                ),
                Tcp(
                    address: "0.0.0.0:14004",
                ),
            ],
            auth_server_address: Some("https://auth.veloren.net"),
            query_address: Some("0.0.0.0:14006"),
            max_players: 100,
            world_seed: 130626853,
            server_name: "Veloren Server",
            day_length: 30.0,
            map_file: None,
            max_view_distance: Some(65),
            max_player_group_size: 6,
            client_timeout: (
                secs: 40,
                nanos: 0,
            ),
            max_player_for_kill_broadcast: None,
            calendar_mode: Auto,
            gameplay: (
                battle_mode: Global(PvP),
                explosion_burn_marks: true,
            ),
            moderation: (
                banned_words_files: [],
                automod: false,
                admins_exempt: true,
            ),
            world: (
                start_time: 32400.0,
            ),
        )
        """;

    public override string BuildStartArguments(GameServer s) => string.Empty;

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
