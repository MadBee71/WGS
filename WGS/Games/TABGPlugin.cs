using System.IO;
using WGS.Models;

namespace WGS.Games;

public class TABGPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "tabg";
    public override string GameName        => "Totally Accurate Battlegrounds";
    public override string Description     => "Comedic physics-based battle royale";
    public override string Category        => "Battle Royale";
    public override int    SteamAppId      => 2311970;
    public override string Executable      => "TABG.exe";
    public override int    DefaultPort      => 7777;
    public override int    DefaultQueryPort => 7777;
    public override int    DefaultMaxPlayers => 16;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    // A new installation's password is kept the same as WGS's, also when it is cleared there. In an existing
    // server's file a password is only set, never removed.
    public override Task OnNewInstallAsync(GameServer s)
    {
        var configPath = Path.Combine(s.InstallPath, "game_settings.txt");
        if (File.Exists(configPath)) MarkManaged(configPath);
        return Task.CompletedTask;
    }

    public override Task PreStartAsync(GameServer s)
    {
        var configPath = Path.Combine(s.InstallPath, "game_settings.txt");
        if (!File.Exists(configPath)) return Task.CompletedTask;

        var lines = File.ReadAllLines(configPath);
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains("ServerName=")) lines[i] = $"ServerName={s.ServerName}";
            else if (lines[i].Contains("Port=")) lines[i] = $"Port={s.ServerPort}";
            else if (lines[i].Contains("MaxPlayers=")) lines[i] = $"MaxPlayers={s.MaxPlayers}";
            else if (lines[i].StartsWith("Password=") && (!string.IsNullOrEmpty(s.ServerPassword) || File.Exists(configPath + ".wgs-managed")))
                lines[i] = $"Password={IniEdit.Clean(s.ServerPassword)}";
        }
        File.WriteAllLines(configPath, lines);
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s) => string.Empty;

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
