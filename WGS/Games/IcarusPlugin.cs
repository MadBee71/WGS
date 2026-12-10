using System.IO;
using WGS.Models;

namespace WGS.Games;

public class IcarusPlugin : GamePluginBase, IA2SQueryPlugin, IConsoleLogPlugin
{
    public override string GameId          => "icarus";
    public override string GameName        => "Icarus";
    public override string Description     => "Session-based survival on an alien world";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 2089300;
    public override int    GameStoreAppId  => 1149460;
    public override string Executable      => "IcarusServer.exe";
    public override int    DefaultPort     => 17777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 8;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    // No -Log: that switch makes the game open its own console window, and the game is a child process of the
    // launcher, so WGS cannot hide it. The server writes Saved\Logs\Icarus.log either way.
    public override string BuildStartArguments(GameServer s)
        => $"-SteamServerName=\"{s.ServerName}\" -Port={s.ServerPort} -QueryPort={s.QueryPort}";

    // Session name, join password and player limit are read from Icarus\Saved\Config\WindowsServer\ServerSettings.ini
    // (section and key names are in the server binary). Only keys WGS has fields for are written; the rest is kept.
    // An empty password field leaves a password already in the file alone.
    public static string SettingsFile(GameServer s) => Path.Combine(s.InstallPath, "Icarus", "Saved", "Config", "WindowsServer", "ServerSettings.ini");
    private const string Section = "/Script/Icarus.DedicatedServerSettings";

    public override Task PreStartAsync(GameServer s)
    {
        IniEdit.Apply(SettingsFile(s), null, lines =>
        {
            var name = IniEdit.Clean(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName);
            IniEdit.Set(lines, Section, "SessionName", name);
            IniEdit.Set(lines, Section, "MaxPlayers", Math.Max(1, s.MaxPlayers).ToString());
            if (!string.IsNullOrEmpty(s.ServerPassword)) IniEdit.Set(lines, Section, "JoinPassword", IniEdit.Clean(s.ServerPassword));
        });
        return Task.CompletedTask;
    }

    // Without -Log the game has no console window of its own, so WGS shows its log file instead. The game rotates
    // the previous Icarus.log to a backup on start, and Windows can give the new file the old creation time, so the
    // run's log is recognised by having been written to since the start.
    public (string Folder, string Pattern) GetConsoleLog(GameServer s) =>
        (Path.Combine(s.InstallPath, "Icarus", "Saved", "Logs"), "Icarus.log");

    public bool LogFileReplacesStdout => true;

    public bool IsRunLog(FileInfo file, DateTime startedUtc) => file.LastWriteTimeUtc >= startedUtc.AddSeconds(-2);

    private static readonly System.Text.RegularExpressions.Regex LogPrefix = new(@"^\[[\d.\-:]+\]\[[ \d]+\]");

    // The timestamp prefix goes (the console shows its own time); every other line stays.
    public string? FormatLogLine(string line)
    {
        var text = LogPrefix.Replace(line, "");
        return text.Trim().Length == 0 ? null : text;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
