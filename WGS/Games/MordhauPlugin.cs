using System.IO;
using WGS.Models;

namespace WGS.Games;

public class MordhauPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "mordhau";
    public override string GameName        => "MORDHAU";
    public override string Description     => "Medieval multiplayer melee combat with deep skill mechanics";
    public override string Category        => "FPS";
    public override int    SteamAppId      => 629800;
    public override int    GameStoreAppId  => 629760;
    public override int    WorkshopAppId   => 629800;

    public string ModTargetDirectory => @"Mordhau/Content/Paks";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => @"Mordhau\Binaries\Win64\MordhauServer-Win64-Shipping.exe";
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 64;
    public override bool   HasRcon         => true;

        public override string  EngineFamily                                     => UnrealRcon.Family;
    public override string? GetKickCommand(string p)                         => UnrealRcon.Kick(p);
    public override string? GetKickCommand(string p, string reason)          => UnrealRcon.Kick(p, reason);
    public override string? GetBanCommand(string p)                          => UnrealRcon.Ban(p);
    public override string? GetBanCommand(string p, string reason)           => UnrealRcon.Ban(p, reason);
    public override string? GetUnbanCommand(string p)                        => UnrealRcon.Unban(p);
    public override string? GetPlayersCommand()                              => UnrealRcon.Players();


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s) =>
        $"MORDHAU -Port={s.ServerPort} -QueryPort={s.QueryPort} -MaxPlayers={s.MaxPlayers} -log";

    // Name, slots and password come from Mordhau\Saved\Config\WindowsServer\Game.ini (section MordhauGameSession).
    // Only keys WGS has fields for are written; an empty password field leaves an existing password alone.
    public static string GameIni(GameServer s) => Path.Combine(s.InstallPath, "Mordhau", "Saved", "Config", "WindowsServer", "Game.ini");
    private const string SessionSection = "/Script/Mordhau.MordhauGameSession";

    public override Task PreStartAsync(GameServer s)
    {
        IniEdit.Apply(GameIni(s), null, lines =>
        {
            var name = IniEdit.Clean(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName);
            IniEdit.Set(lines, SessionSection, "ServerName", name);
            IniEdit.Set(lines, SessionSection, "MaxSlots", Math.Max(1, s.MaxPlayers).ToString());
            if (!string.IsNullOrEmpty(s.ServerPassword)) IniEdit.Set(lines, SessionSection, "ServerPassword", IniEdit.Clean(s.ServerPassword));
            // RCON (kick, ban, player list, shutdown) is off until the server has a password and a port.
            if (!string.IsNullOrWhiteSpace(s.RconPassword) && s.RconPort > 0)
            {
                IniEdit.Set(lines, SessionSection, "RconPassword", IniEdit.Clean(s.RconPassword));
                IniEdit.Set(lines, SessionSection, "RconPort", s.RconPort.ToString());
            }
        });
        return Task.CompletedTask;
    }

    // Clean stop over RCON (used only when an RCON password and port are set; otherwise Stop ends the process as before).
    public override string[]? GetRconStopCommand(GameServer server) => ["shutdown"];

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
