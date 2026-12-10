using System.IO;
using WGS.Models;

namespace WGS.Games;

public class SCUMPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "scum";
    public override string GameName        => "SCUM";
    public override string Description     => "Open world survival with advanced mechanics";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 3792580;
    public override int    WorkshopAppId   => 3792580;

    public string ModTargetDirectory => "mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n)
        => GroupDHelper.OnModDownloadedAsync(s, w, id, n, "SCUM/Binaries/Win64/ServerSettings.ini", "Mods");
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)
        => GroupDHelper.OnModRemovedAsync(s, id, "SCUM/Binaries/Win64/ServerSettings.ini");
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override int    GameStoreAppId  => 513710;
    public override string Executable      => @"SCUM\Binaries\Win64\SCUMServer.exe";
    public override int    DefaultPort     => 10000;
    public override int    DefaultQueryPort => 10002;
    public override int    DefaultMaxPlayers => 32;
    public override bool   HasRcon         => true;

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
        => $"-port={s.ServerPort} -QueryPort={s.QueryPort} -MaxPlayers={s.MaxPlayers} -log";

    // Server name and password are read from SCUM\Saved\Config\WindowsServer\ServerSettings.ini, section [General]
    // (keys scum.ServerName / scum.ServerPassword / scum.MaxPlayers are in the server binary). Only keys WGS has fields
    // for are written; an empty password field leaves a password already in the file alone.
    public static string SettingsFile(GameServer s) => Path.Combine(s.InstallPath, "SCUM", "Saved", "Config", "WindowsServer", "ServerSettings.ini");

    public override Task PreStartAsync(GameServer s)
    {
        var fresh = !File.Exists(SettingsFile(s));
        IniEdit.Apply(SettingsFile(s), null, lines =>
        {
            // A new file needs the settings version line, otherwise the server throws the file away and writes its defaults.
            if (fresh) IniEdit.Set(lines, "General", "scum.ServerSettingsVersion", "7");
            var name = IniEdit.Clean(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName);
            IniEdit.Set(lines, "General", "scum.ServerName", name);
            IniEdit.Set(lines, "General", "scum.MaxPlayers", Math.Max(1, s.MaxPlayers).ToString());
            if (!string.IsNullOrEmpty(s.ServerPassword)) IniEdit.Set(lines, "General", "scum.ServerPassword", IniEdit.Clean(s.ServerPassword));
        });
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
