using System.IO;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

public class StormworksPlugin : GamePluginBase
{
    public override string GameId          => "stormworks";
    public override string GameName        => "Stormworks: Build and Rescue";
    public override string Description     => "Vehicle-building rescue simulation — needs a Steam account that owns the game";
    public override string Category        => "Simulation";
    // The separate "Stormworks Dedicated Server" tool (1247090) now only holds a stub that says the server ships
    // with the base game. The server is server64.exe in the game's own files (573090), which needs a Steam login
    // that owns the game.
    public override int    SteamAppId      => 573090;
    public override int    GameStoreAppId  => 573090;
    public override bool   RequiresSteamLogin => true;
    public override string Executable      => "server64.exe";
    // The game uses consecutive ports starting at the server port; the query port stands for the next one
    // so the firewall rule covers it.
    public override int    DefaultPort      => 25564;
    public override int    DefaultQueryPort => 25565;
    public override int    DefaultMaxPlayers => 8;

    /// <summary>Config (server_config.xml) and saves go here via +server_dir.</summary>
    public static string DataDir(GameServer s) => Path.Combine(s.InstallPath, "server_data");

    public override Task PreStartAsync(GameServer s)
    {
        Directory.CreateDirectory(DataDir(s));
        var configPath = Path.Combine(DataDir(s), "server_config.xml");
        if (File.Exists(configPath))
        {
            var content = File.ReadAllText(configPath);
            content = Regex.Replace(content, "port=\"[0-9]+\"", $"port=\"{s.ServerPort}\"");
            File.WriteAllText(configPath, content);
        }
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s) => $"+server_dir \"{DataDir(s)}\"";

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
