using System.IO;
using WGS.Models;

namespace WGS.Games;

public class SoldatPlugin : GamePluginBase
{
    public override string GameId          => "soldat";
    public override string GameName        => "Soldat";
    public override string Description     => "Classic 2D run-and-gun multiplayer shooter";
    public override string Category        => "FPS";
    public override int    SteamAppId      => 638500;
    public override int    GameStoreAppId  => 298900;
    public override string Executable      => "soldatserver.exe";
    public override int    DefaultPort     => 23073;
    public override int    DefaultQueryPort => 23073;
    public override int    DefaultMaxPlayers => 16;

    private static string IniPath(GameServer s) => Path.Combine(s.InstallPath, "soldat.ini");

    // -k is the game password (the server's own -help).
    public override string BuildStartArguments(GameServer s)
        => string.IsNullOrEmpty(s.ServerPassword) ? "-dedicated -start" : $"-dedicated -start -k \"{s.ServerPassword.Replace("\"", "")}\"";

    public override Task OnNewInstallAsync(GameServer s)
    {
        if (File.Exists(IniPath(s))) MarkManaged(IniPath(s));
        return Task.CompletedTask;
    }

    public override Task PreStartAsync(GameServer s)
    {
        if (File.Exists(IniPath(s)))
            WriteManagedConfig(IniPath(s), "", t => ConfigText.Ini(t, "NETWORK",
                ("Server_Name", s.ServerName), ("Port", s.ServerPort.ToString()),
                ("Max_Players", s.MaxPlayers.ToString()), ("Game_Password", s.ServerPassword ?? "")));
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
