using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WGS.Models;

namespace WGS.Games;

public class OnsetPlugin : GamePluginBase, IConsoleLogPlugin
{
    public override string GameId          => "onset";
    public override string GameName        => "Onset";
    public override string Description     => "GTA-inspired sandbox roleplay engine with a scriptable dedicated server";
    public override string Category        => "Open World";
    public override int    SteamAppId      => 1204170;
    public override string Executable      => "OnsetServer.exe";
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 7776;
    public override int    DefaultMaxPlayers => 32;

    public override string BuildStartArguments(GameServer s) => string.Empty;

    // With its output redirected (and in a visible console window of its own) the server stops at once with
    // 0xC0000409 and no output; started with a hidden console of its own it runs (checked by starting it each way).
    // WGS shows its log file, server_log.txt, instead.
    public bool OwnHiddenConsole => true;
    public bool LogFileReplacesStdout => true;
    public (string Folder, string Pattern) GetConsoleLog(GameServer s) => (s.InstallPath, "server_log.txt");
    public bool IsRunLog(FileInfo file, DateTime startedUtc) => file.LastWriteTimeUtc >= startedUtc.AddSeconds(-2);
    public string? FormatLogLine(string line) => line.Length == 0 ? null : line;

    // The server adds every run to the end of server_log.txt; the previous run's log is moved aside so the console
    // starts with this run.
    public override Task PreStartAsync(GameServer s)
    {
        var log = Path.Combine(s.InstallPath, "server_log.txt");
        try { if (File.Exists(log)) File.Move(log, Path.Combine(s.InstallPath, "server_log.previous.txt"), overwrite: true); } catch { }
        WriteConfig(s);
        return Task.CompletedTask;
    }

    // server_config.json as shipped binds the game port to 127.0.0.1 ("Listening on 127.0.0.1"), so nobody else
    // could join; 0.0.0.0 listens on every address (checked by starting the server both ways). The name, port,
    // player limit and password set in WGS go in the same file; everything else in it stays as the user set it.
    private static void WriteConfig(GameServer s)
    {
        var path = Path.Combine(s.InstallPath, "server_config.json");
        if (!File.Exists(path)) return;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root == null) return;
            var ip = (s.ServerIp ?? "").Trim();
            var current = root["ipaddress"]?.GetValue<string>() ?? "";
            if (ip.Length > 0 && ip != "127.0.0.1") root["ipaddress"] = ip;
            else if (current is "" or "127.0.0.1") root["ipaddress"] = "0.0.0.0";
            root["port"] = s.ServerPort;
            root["maxplayers"] = s.MaxPlayers;
            if (!string.IsNullOrWhiteSpace(s.ServerName)) { root["servername"] = s.ServerName; root["servername_short"] = s.ServerName; }
            root["password"] = s.ServerPassword ?? "";
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public override bool UseCtrlCStop => true;

    // Gamemode, packages and the rest of the settings live in server_config.json next to OnsetServer.exe.
    public override List<ConfigField> GetConfigFields() => BaseFields();

    public override Dictionary<string, string> GetDefaultSettings() => new();
}
