using System.IO;
using WGS.Models;

namespace WGS.Games;

public class HumanitZPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "humanitz";
    public override string GameName        => "HumanitZ";
    public override string Description     => "Open-world zombie survival co-op";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 2728330;
    public override string Executable      => @"HumanitZServer\Binaries\Win64\HumanitZServer-Win64-Shipping.exe";
    public override int    DefaultPort      => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 16;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
        => $"-Port={s.ServerPort} -QueryPort={s.QueryPort} -log";

    // The server's ReadMe: GameServerSettings.ini is made from the shipped REF_GameServerSettings.ini.
    public override Task PreStartAsync(GameServer s)
    {
        var folder = Path.Combine(s.InstallPath, "HumanitZServer");
        var reference = Path.Combine(folder, "REF_GameServerSettings.ini");
        if (File.Exists(reference))
            WriteManagedConfig(Path.Combine(folder, "GameServerSettings.ini"), File.ReadAllText(reference), t => ConfigText.Ini(t, "Host Settings",
                ("ServerName", ConfigText.Quoted(s.ServerName)), ("Password", ConfigText.Quoted(s.ServerPassword)),
                ("MaxPlayers", s.MaxPlayers.ToString())));
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
