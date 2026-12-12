using System.IO;
using WGS.Models;

namespace WGS.Games;

public class OpenMPPlugin : GamePluginBase
{
    public override string GameId          => "openmp";
    public override string GameName        => "open.mp";
    public override string Description     => "Actively maintained successor to SA-MP — GTA: San Andreas multiplayer roleplay/freeroam";
    public override string Category        => "Open World";
    public override int    SteamAppId      => 0; // free, open source — downloaded directly from GitHub releases
    public override IReadOnlyList<string> OwnerFiles => [@"config.json", @"bans.json"];
    public override string Executable      => "omp-server.exe";
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 7777;
    public override int    DefaultMaxPlayers => 50;

    public override Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server)
        => Task.FromResult<(string, string)?>(("latest", "https://github.com/openmultiplayer/open.mp/releases/latest/download/open.mp-win-x86.zip"));

    private const string ManagedMarker = "wgs-settings.txt";

    public override Task OnNewInstallAsync(GameServer s)
    {
        File.WriteAllText(Path.Combine(s.InstallPath, ManagedMarker), "WGS writes its server settings (name, port, player limit, passwords) into config.json at start.");
        return Task.CompletedTask;
    }

    public override Task PreStartAsync(GameServer s)
    {
        var path = Path.Combine(s.InstallPath, "config.json");
        if (!File.Exists(path)) { WriteConfigIfMissing(path, BuildConfig(s)); return Task.CompletedTask; }
        if (File.Exists(Path.Combine(s.InstallPath, ManagedMarker))) ApplySettings(path, s);
        return Task.CompletedTask;
    }

    // Changes only WGS's own fields; everything else in config.json stays.
    private void ApplySettings(string path, GameServer s)
    {
        System.Text.Json.Nodes.JsonObject? json;
        try { json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject; }
        catch (System.Text.Json.JsonException) { return; }   // never replace a file that cannot be read
        if (json == null) return;
        System.Text.Json.Nodes.JsonObject Section(string key)
        {
            if (json[key] is System.Text.Json.Nodes.JsonObject o) return o;
            var created = new System.Text.Json.Nodes.JsonObject();
            json[key] = created;
            return created;
        }
        if (!string.IsNullOrWhiteSpace(s.ServerName)) json["name"] = s.ServerName;
        json["max_players"] = s.MaxPlayers;
        json["password"] = s.ServerPassword ?? "";
        Section("network")["port"] = s.ServerPort;
        Section("artwork")["port"] = s.ServerPort;
        Section("rcon")["password"] = S(s, "rconPassword", "");
        Section("rcon")["enable"] = true;
        File.WriteAllText(path, json.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
    }

    private string BuildConfig(GameServer s)
    {
        var name = string.IsNullOrWhiteSpace(s.ServerName) ? "WGS open.mp Server" : s.ServerName;
        var rcon = S(s, "rconPassword", "");
        return
            $$"""
            {
              "network": {
                "port": {{s.ServerPort}}
              },
              "name": "{{name}}",
              "max_players": {{s.MaxPlayers}},
              "rcon": {
                "password": "{{rcon}}",
                "enable": true
              }
            }
            """;
    }

    public override string? ValidateBeforeStart(GameServer server)
    {
        var pass = S(server, "rconPassword", "");
        return string.IsNullOrWhiteSpace(pass) || pass == "changeme"
            ? "open.mp refuses to start with an empty or default RCON password. Set one in Settings → RCON password."
            : null;
    }

    public override string BuildStartArguments(GameServer s) => string.Empty;

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["rconPassword"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "rconPassword", Label = "RCON password", FieldType = ConfigFieldType.Password, DefaultValue = "",
                    Description = "Required — open.mp will not start with an empty or default password." },
        ]);
        return fields;
    }
}
