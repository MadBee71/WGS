using System.IO;
using System.Text.Json;
using WGS.Models;

namespace WGS.Games;

public class SapiensPlugin : GamePluginBase
{
    public override string GameId          => "sapiens";
    public override string GameName        => "Sapiens";
    public override string Description     => "Colony survival across generations";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 2886350;
    public override int    GameStoreAppId  => 1060230;
    public override string Executable      => "SapiensServer.exe";
    // The game uses two UDP ports: --port and the one above it (16161 and 16162 by default).
    // The query port stands for that second port so the firewall rule covers it.
    public override int    DefaultPort     => 16161;
    public override int    DefaultQueryPort => 16162;
    // The built-in http server (--http-port, 16168 by default).
    public override int    DefaultSteamPort => 16168;
    public override int    DefaultMaxPlayers => 16;

    // "Type 'stop' to exit cleanly" — the server saves the world first.
    public override string? GetStopCommand(GameServer server) => "stop";
    public override int StopCommandTimeoutSeconds => 60;

    /// <summary>All save data lives here (--savedir), so backups and the install stay together.</summary>
    public static string SaveRoot(GameServer s) => Path.Combine(s.InstallPath, "savedata");

    // Run without options the server only loads the most recent world, and with none it prints its help
    // text and exits. So the first start creates the world (--new) and later starts load it by name (--load).
    public override string BuildStartArguments(GameServer s)
    {
        var world = S(s, "worldName", "WGS World").Replace("\"", "");
        var mode = WorldExists(s, world) ? "--load" : "--new";
        var args = $"{mode} \"{world}\" --server-id wgs --savedir \"{SaveRoot(s)}\" --port {s.ServerPort}";
        var http = s.SteamPort > 0 ? s.SteamPort : DefaultSteamPort;
        args += $" --http-port {http}";
        if (S(s, "advertise", "false").Equals("true", StringComparison.OrdinalIgnoreCase)) args += " --advertise";
        return args;
    }

    // --savedir must exist before the server starts.
    public override Task PreStartAsync(GameServer server)
    {
        Directory.CreateDirectory(SaveRoot(server));
        return Task.CompletedTask;
    }

    private static bool WorldExists(GameServer s, string name)
    {
        var worlds = Path.Combine(SaveRoot(s), "sapiens", "players", "wgs", "worlds");
        if (!Directory.Exists(worlds)) return false;
        foreach (var info in Directory.EnumerateFiles(worlds, "info.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(info));
                if (doc.RootElement.TryGetProperty("value0", out var v) &&
                    v.TryGetProperty("worldName", out var n) &&
                    string.Equals(n.GetString(), name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        return false;
    }

    // Name, password and player limit are set per world in config.lua (in the world's save folder),
    // not on the command line, so only the fields the server actually uses are shown.
    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields().Where(f => f.Key is not ("serverName" or "maxPlayers" or "serverPass")).ToList();
        fields.AddRange([
            new() { Key = "worldName", Label = "World name", FieldType = ConfigFieldType.Text, DefaultValue = "WGS World",
                    Description = "Created on the first start, loaded on later starts. Settings such as max players and the allow list are in config.lua in the world's folder under savedata." },
            new() { Key = "advertise", Label = "Show in public server list", FieldType = ConfigFieldType.Toggle, DefaultValue = "false" },
        ]);
        return fields;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldName"] = "WGS World",
        ["advertise"] = "false",
    };
}
