using System.IO;
using WGS.Models;

namespace WGS.Games;

public class TheIslePlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "theisle";
    public override string GameName        => "The Isle";
    public override string Description     => "Dinosaur survival on a massive open island (Evrima)";
    public override string Category        => "Survival";
    public override int    SteamAppId       => 412680;
    public override int    WorkshopAppId   => 412680;

    public string ModTargetDirectory => @"TheIsle/Content/Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override int    GameStoreAppId   => 376210;
    public override string SteamBranch      => "evrima";
    public override string Executable       => @"TheIsle\Binaries\Win64\TheIsleServer-Win64-Shipping.exe";
    public override int    DefaultPort      => 7777;
    public override int    DefaultQueryPort => 27020;
    public override int    DefaultMaxPlayers => 75;
    public override bool   UseCtrlCStop      => true;

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    internal static string ConfigDir(GameServer s) => Path.Combine(s.InstallPath, "TheIsle", "Saved", "Config", "WindowsServer");
    internal static string SavedDir(GameServer s)  => Path.Combine(s.InstallPath, "TheIsle", "Saved");
    private  static string EngineIni(GameServer s) => Path.Combine(ConfigDir(s), "Engine.ini");

    // Evrima reads the server name, player count, password and RCON from Game.ini; on the command line only the map
    // and the ports count.
    public override string BuildStartArguments(GameServer s)
    {
        var map = S(s, "map", "Gateway");
        var multiHome = !string.IsNullOrEmpty(s.ServerIp) && s.ServerIp != "0.0.0.0" ? $"?MultiHome={s.ServerIp}" : "";
        return $"{map}?listen{multiHome}?Port={s.ServerPort}?QueryPort={s.QueryPort} -log";
    }

    // Without an Epic Online Services client in Engine.ini the server stops at once
    // ("ClientCredentials.ClientId must be an ANSI string ..."). The server removes Engine.ini when it shuts down
    // cleanly, so the values are written again at every start. These are the shared dedicated-server credentials
    // every Evrima server uses (not personal ones); a server's own settings or hand-made Engine.ini values win.
    private const string SharedEosClientId     = "xyza7891gk5PRo3J7G9puCJGFJjmEguW";
    private const string SharedEosClientSecret = "pKWl6t5i9NJK8gTpVlAxzENZ65P8hYzodV8Dqe5Rlc8";

    public override string? ValidateBeforeStart(GameServer s)
    {
        AdoptEngineIniCredentials(s);
        return null;
    }

    private static void AdoptEngineIniCredentials(GameServer s)
    {
        if (!File.Exists(EngineIni(s))) return;
        var lines = File.ReadAllLines(EngineIni(s)).ToList();
        var id = GetIni(lines, "EpicOnlineServices", "DedicatedServerClientId");
        var secret = GetIni(lines, "EpicOnlineServices", "DedicatedServerClientSecret");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret)) return;
        s.GameSpecificSettings ??= new();
        if (!s.GameSpecificSettings.TryGetValue("eosClientId", out var have) || string.IsNullOrWhiteSpace(have))
        {
            s.GameSpecificSettings["eosClientId"] = id;
            s.GameSpecificSettings["eosClientSecret"] = secret;
        }
    }

    public override Task PreStartAsync(GameServer s)
    {
        Directory.CreateDirectory(ConfigDir(s));

        var id = S(s, "eosClientId", "").Trim();
        var secret = S(s, "eosClientSecret", "").Trim();
        if (id.Length == 0 || secret.Length == 0) { id = SharedEosClientId; secret = SharedEosClientSecret; }
        {
            var engineLines = File.Exists(EngineIni(s)) ? File.ReadAllLines(EngineIni(s)).ToList() : [];
            SetIni(engineLines, "EpicOnlineServices", "DedicatedServerClientId", id);
            SetIni(engineLines, "EpicOnlineServices", "DedicatedServerClientSecret", secret);
            File.WriteAllLines(EngineIni(s), engineLines);
        }

        var game = Path.Combine(ConfigDir(s), "Game.ini");
        var lines = File.Exists(game) ? File.ReadAllLines(game).ToList() : [];
        const string session = "/Script/TheIsle.TIGameSession";
        SetIni(lines, session, "ServerName", Quote(s.ServerName));
        SetIni(lines, session, "MaxPlayerCount", s.MaxPlayers.ToString());
        SetIni(lines, session, "MapName", S(s, "map", "Gateway"));
        SetIni(lines, session, "bServerPassword", string.IsNullOrEmpty(s.ServerPassword) ? "false" : "true");
        SetIni(lines, session, "ServerPassword", Quote(s.ServerPassword ?? ""));
        if (!string.IsNullOrEmpty(s.RconPassword))
        {
            SetIni(lines, session, "bRconEnabled", "true");
            SetIni(lines, session, "RconPassword", Quote(s.RconPassword));
            SetIni(lines, session, "RconPort", GetRconPort(s).ToString());
        }
        File.WriteAllLines(game, lines);
        return Task.CompletedTask;
    }

    public override int GetRconPort(GameServer s) => s.RconPort > 0 ? s.RconPort : 8888;

    private static string Quote(string v) => "\"" + v.Replace("\"", "").Replace("\r", "").Replace("\n", "") + "\"";

    private static string? GetIni(List<string> lines, string section, string key)
    {
        var inSection = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { inSection = line.Equals($"[{section}]", StringComparison.OrdinalIgnoreCase); continue; }
            var eq = line.IndexOf('=');
            if (inSection && eq > 0 && line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return line[(eq + 1)..].Trim();
        }
        return null;
    }

    private static void SetIni(List<string> lines, string section, string key, string value)
    {
        var start = lines.FindIndex(l => l.Trim().Equals($"[{section}]", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.Add($"[{section}]");
            lines.Add($"{key}={value}");
            return;
        }
        var end = start + 1;
        while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
        for (var i = start + 1; i < end; i++)
        {
            var eq = lines[i].IndexOf('=');
            if (eq > 0 && lines[i][..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { lines[i] = $"{key}={value}"; return; }
        }
        var at = end;
        while (at > start + 1 && lines[at - 1].Trim().Length == 0) at--;
        lines.Insert(at, $"{key}={value}");
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["map"] = "Gateway",
        ["eosClientId"] = "",
        ["eosClientSecret"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "map", Label = "Map", FieldType = ConfigFieldType.Dropdown, DefaultValue = "Gateway",
                    Options = ["Gateway"] },
            new() { Key = "eosClientId", Label = "EOS client id", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "Optional. Empty = the shared Evrima server credentials are used. Written to Engine.ini at every start." },
            new() { Key = "eosClientSecret", Label = "EOS client secret", FieldType = ConfigFieldType.Password, DefaultValue = "",
                    Description = "Optional, goes with the client id above." },
        ]);
        return fields;
    }
}
