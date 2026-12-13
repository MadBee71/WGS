using System.Collections.Generic;
using System.IO;
using System.Linq;
using WGS.Models;

namespace WGS.Games;

public class PlainsOfPainPlugin : GamePluginBase
{
    public override string GameId          => "plainsofpain";
    public override string GameName        => "Plains of Pain";
    public override string Description     => "Top-down survival sandbox";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 2227360;
    public override string Executable      => "PlainsOfPain.exe";
    public override int    DefaultPort      => 7777;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 16;

    // With -config the server takes port, name and player limit from the JSON file and ignores them on the command
    // line. WGS writes configs/wgs.json: the owner's configs/default.json with WGS's values, so world settings
    // stay as they are and default.json itself is not changed.
    public override Task PreStartAsync(GameServer s)
    {
        var configs = Path.Combine(s.InstallPath, "configs");
        var source = Path.Combine(configs, "default.json");
        if (!File.Exists(source)) return Task.CompletedTask;
        var text = ConfigText.Json(File.ReadAllText(source), root =>
        {
            root["serverName"] = s.ServerName;
            root["port"] = s.ServerPort;
            root["queryPort"] = s.QueryPort;
            root["maxPlayers"] = s.MaxPlayers;
            // Empty in WGS: whatever default.json has stays.
            if (!string.IsNullOrEmpty(s.ServerPassword)) root["password"] = s.ServerPassword;
        });
        File.WriteAllText(Path.Combine(configs, "wgs.json"), text);
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s)
        => $"-ignorecompilererrors -config {(File.Exists(Path.Combine(s.InstallPath, "configs", "default.json")) ? "configs/wgs.json" : "configs/default.json")} " +
           "-userdir ./save-dir -nographics -batchmode";

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
