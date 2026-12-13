using System.IO;
using WGS.Models;

namespace WGS.Games;

public class GroundBranchPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "groundbranch";
    public override string GameName        => "GROUND BRANCH";
    public override string Description     => "Tactical multiplayer FPS — serverconfig folder is generated on first launch";
    public override string Category        => "FPS";
    public override int    SteamAppId      => 476400; // dedicated server build — different from the game's own appid
    public override int    GameStoreAppId  => 16900;
    public override string Executable      => "GroundBranchServer.exe";
    public override int    DefaultPort      => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 10;

    // The server writes ServerConfig\\Server.ini itself on its first start.
    private static string ConfigPath(GameServer s) => Path.Combine(s.InstallPath, "GroundBranch", "ServerConfig", "Server.ini");

    private static string Apply(string text, GameServer s) => ConfigText.Ini(text, "/Script/RBZooKeeper.ZKServer",
        ("ServerName", s.ServerName), ("ServerPassword", s.ServerPassword ?? ""), ("MaxPlayers", s.MaxPlayers.ToString()));

    public override Task OnNewInstallAsync(GameServer s)
    {
        if (!File.Exists(ConfigPath(s))) WriteManagedConfig(ConfigPath(s), "", t => Apply(t, s));
        return Task.CompletedTask;
    }

    public override Task PreStartAsync(GameServer s)
    {
        if (File.Exists(ConfigPath(s))) WriteManagedConfig(ConfigPath(s), "", t => Apply(t, s));
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s)
        => $"-log -port={s.ServerPort} -queryport={s.QueryPort}";

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
