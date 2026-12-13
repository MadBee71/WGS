using System.IO;
using WGS.Models;

namespace WGS.Games;

public class EchoesOfElysiumPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "echoesofelysium";
    public override string GameName        => "Echoes of Elysium";
    public override string Description     => "Co-op survival crafting game";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 2915100;
    public override string Executable      => "ElysiumServer.exe";
    public override int    GameStoreAppId  => 2644050;

    // Without an app id the server stops at once: "Failed to initialize Steamworks API [err=Can't determine AppID]"
    // then "Failed to initialize host service" (checked by running it). The game's app id is what the server list uses.
    // Ctrl+C is the server's shutdown signal: it saves the world ("Save file created") and exits.
    public override bool UseCtrlCStop => true;

    public override Dictionary<string, string> GetProcessEnvironmentVariables(GameServer server) => new() { ["SteamAppId"] = "2644050" };
    public override int    DefaultPort      => 27017;
    public override int    DefaultQueryPort => 27017;
    public override int    DefaultMaxPlayers => 16;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override Task PreStartAsync(GameServer s)
    {
        WriteManagedConfig(Path.Combine(s.InstallPath, "config.json"),
            """
            {
              "backupFreqMins": 30,
              "backupsEnabled": "true",
              "enableProfiling": "true",
              "gameDataDir": "./GameData/",
              "logsDir": "./logs/",
              "maxBackups": 5,
              "saveFreqMins": 5,
              "worldDataDir": "./world/"
            }
            """,
            text => ConfigText.Json(text, json =>
            {
                json["address"]  = s.ServerIp;
                json["name"]     = s.ServerName;
                json["password"] = s.ServerPassword ?? "";
                json["port"]     = s.ServerPort;
                json["maxConnections"] = s.MaxPlayers;
            }));
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s)
        => "--config ./config.json";

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
