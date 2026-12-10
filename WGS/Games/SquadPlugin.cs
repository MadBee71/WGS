using System.IO;
using WGS.Models;

namespace WGS.Games;

public class SquadPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "squad";
    public override string GameName        => "Squad";
    public override string Description     => "Large-scale military teamwork FPS with realistic gunplay";
    public override string Category        => "Military";
    public override int    SteamAppId      => 403240;
    public override int    WorkshopAppId   => 393380;

    public string ModTargetDirectory => "mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n)
        => GroupDHelper.OnModDownloadedAsync(s, w, id, n, "SquadGame/ServerConfig/Mods.cfg", "ModList");
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)
        => GroupDHelper.OnModRemovedAsync(s, id, "SquadGame/ServerConfig/Mods.cfg");
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override int    GameStoreAppId  => 393380;
    public override string Executable      => "SquadGameServer.exe";
    public override int    DefaultPort     => 7787;
    public override int    DefaultQueryPort => 27165;
    public override int    DefaultMaxPlayers => 100;
    public override bool   HasRcon         => true;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s) =>
        // "+PORT" is not read (the server then listens on 7777); the game takes Port=, QueryPort= and FIXEDMAXPLAYERS= as they are.
        $"Port={s.ServerPort} QueryPort={s.QueryPort} FIXEDMAXPLAYERS={s.MaxPlayers}";

    // Name, player limit and password are read from SquadGame\ServerConfig\Server.cfg (the file ships with the server;
    // ServerPassword is one of its keys in the server binary). An empty password field leaves an existing password alone.
    public static string ServerCfg(GameServer s) => Path.Combine(s.InstallPath, "SquadGame", "ServerConfig", "Server.cfg");

    public override Task PreStartAsync(GameServer s)
    {
        IniEdit.Apply(ServerCfg(s), null, lines =>
        {
            var name = IniEdit.Clean(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName).Replace("\"", "'");
            IniEdit.SetPlain(lines, "ServerName", $"\"{name}\"");
            IniEdit.SetPlain(lines, "MaxPlayers", Math.Max(1, s.MaxPlayers).ToString());
            if (!string.IsNullOrEmpty(s.ServerPassword)) IniEdit.SetPlain(lines, "ServerPassword", $"\"{IniEdit.Clean(s.ServerPassword).Replace("\"", "'")}\"");
        });
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
