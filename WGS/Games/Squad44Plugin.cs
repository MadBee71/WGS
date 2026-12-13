using System.IO;
using WGS.Models;

namespace WGS.Games;

public class Squad44Plugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "squad44";
    public override string GameName        => "Squad 44";
    public override string Description     => "Large-scale WWII teamwork FPS (formerly Post Scriptum)";
    public override string Category        => "Military";
    public override int    SteamAppId      => 746200;
    public override int    GameStoreAppId  => 736220;
    public override string Executable      => @"PostScriptum\Binaries\Win64\PostScriptumServer.exe";
    public override int    DefaultPort      => 7787;
    public override int    DefaultQueryPort => 27165;
    public override int    DefaultMaxPlayers => 80;
    public override bool   HasRcon          => true;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
        => $"Port={s.ServerPort} QueryPort={s.QueryPort} FIXEDMAXPLAYERS={s.MaxPlayers} -log";

    private static string ConfigPath(GameServer s) => Path.Combine(s.InstallPath, "PostScriptum", "ServerConfig", "Server.cfg");

    public override Task OnNewInstallAsync(GameServer s)
    {
        if (File.Exists(ConfigPath(s))) MarkManaged(ConfigPath(s));
        return Task.CompletedTask;
    }

    public override Task PreStartAsync(GameServer s)
    {
        if (File.Exists(ConfigPath(s)))
            WriteManagedConfig(ConfigPath(s), "", t => ConfigText.Plain(t,
                ("ServerName", ConfigText.Quoted(s.ServerName)), ("MaxPlayers", s.MaxPlayers.ToString()), ("ServerPassword", s.ServerPassword ?? "")));
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
