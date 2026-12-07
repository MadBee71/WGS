using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

public class ArmaReforgerPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId        => "armareforger";
    public override string GameName      => "Arma Reforger";
    public override string Description   => "Military sandbox with mod support via Bohemia Workshop";
    public override string Category      => "Military";
    public override int    SteamAppId    => 1874900;
    public override int    GameStoreAppId => 1874880;
    public override int    WorkshopAppId  => 1874880;
    public override string Executable    => "ArmaReforgerServer.exe";

    public string ModTargetDirectory => string.Empty;
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupAHelper.OnModDownloadedAsync(s, w, id);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupAHelper.OnModRemovedAsync(s, w, id);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _)      => GroupAHelper.BuildModArguments(ids);
    public override int    DefaultPort      => 2302;
    public override int    DefaultQueryPort => 17777;
    public override int    DefaultMaxPlayers => 16;
    public override bool   HasRcon          => true;
    public override string EngineFamily     => "battleye";

    // A2S query — Reforger exposes Steam Query on -a2sPort instead of RCON
    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort;

    public override string? GetPlayersCommand()               => "players";
    public override string? GetBroadcastCommand(string msg)   => $"say -1 {msg}";
    // Arma Reforger RCON kick takes the player UID
    public override string? GetKickCommand(string target)              => $"kick {target}";
    public override string? GetKickCommand(string target, string reason) => $"kick {target}";
    public override string? GetBanCommand(string target)               => $"ban {target}";
    public override string? GetBanCommand(string target, string reason) => $"ban {target}";

    // The RCON port WGS writes into a new serverConfig.json; the RCON tab has to use the same one.
    public override int GetRconPort(GameServer server) => server.RconPort > 0 ? server.RconPort : 19999;

    public override string BuildStartArguments(GameServer s)
    {
        var cfg = S(s, "configFile", "serverConfig.json");
        var profile = UsesInstallProfile(s) ? $" -profile \"{InstallProfileBase(s)}\"" : "";
        // -logStats: the server writes "FPS: 60.0, frame time (avg: ...)" once a minute - WGS shows it as the tick rate in
        // the server's header and keeps the line itself out of the console.
        var stats = Regex.IsMatch(s.CustomArgs ?? "", @"(^|\s)-logStats(\s|$)", RegexOptions.IgnoreCase) ? "" : " -logStats 60000";
        return $"-config \"{s.InstallPath}\\{cfg}\"{profile} -bindPort {s.ServerPort} -a2sPort {s.QueryPort} -maxFPS 60{stats}";
    }

    public override TickRate? ParseTickRateLogLine(string line) => TickRateParsers.ReforgerLog(line);
    public override bool HasLogTickRate => true;

    // The stats line only feeds the tick rate shown in the server's header, so it is kept out of the console.
    public override bool IsNoiseLine(string line) => base.IsNoiseLine(line) || TickRateParsers.ReforgerLog(line) != null;

    // Without -profile the server keeps its logs and saves in Documents\My Games\ArmaReforger — the folder the
    // game itself uses on that PC. New servers keep them in the install folder instead. A server that already
    // ran (its config exists but there is no profile folder in the install) keeps the old place, so its saves
    // stay in use.
    private static string InstallProfileBase(GameServer s) => Path.Combine(s.InstallPath, "profile");
    private static bool OwnProfileArg(GameServer s) =>
        Regex.IsMatch(s.CustomArgs ?? "", @"(^|\s)-profile(\s|$)", RegexOptions.IgnoreCase);
    private static bool UsesInstallProfile(GameServer s) => !OwnProfileArg(s) && Directory.Exists(InstallProfileBase(s));

    /// <summary>The server's own data (saves and settings): the "profile" folder inside its profile location.</summary>
    public static string ProfileDataDir(GameServer s) => UsesInstallProfile(s)
        ? Path.Combine(InstallProfileBase(s), "profile")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "ArmaReforger", "profile");

    // The server refuses to start ("JSON is invalid" ... "Game destroyed") when the RCON password is shorter than
    // 3 characters or has a space — and the config WGS wrote had an empty one unless an admin password was set.
    private static bool ValidRconPassword(string? p) => p != null && p.Length >= 3 && !p.Contains(' ');

    private string AdminPassword(GameServer server)
    {
        var admin = S(server, "adminPassword", "");
        if (ValidRconPassword(admin)) return admin;
        admin = ValidRconPassword(server.RconPassword) ? server.RconPassword
              : Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        // Shown in the settings ("Admin / RCON password") and kept as the WGS RCON password so the RCON tab can
        // connect; WGS saves the server when it makes an RCON password.
        server.GameSpecificSettings["adminPassword"] = admin;
        if (!ValidRconPassword(server.RconPassword)) server.RconPassword = admin;
        return admin;
    }

    // A config written by an older WGS (or by hand) with an RCON password the server refuses gets a valid one.
    private async Task FixRconPasswordAsync(GameServer server, string cfgPath)
    {
        try
        {
            var root = JsonNode.Parse(await File.ReadAllTextAsync(cfgPath));
            if (root?["rcon"] is not JsonObject rcon) return;
            if (ValidRconPassword(rcon["password"]?.GetValue<string>())) return;
            var admin = AdminPassword(server);
            rcon["password"] = admin;
            if (root["game"] is JsonObject game && string.IsNullOrEmpty(game["passwordAdmin"]?.GetValue<string>()))
                game["passwordAdmin"] = admin;
            await File.WriteAllTextAsync(cfgPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    // Creates a minimal serverConfig.json on first run if one doesn't exist.
    // If the user has already customised it, we leave it untouched — except an RCON password the server refuses.
    public override async Task PreStartAsync(GameServer server)
    {
        var cfgRelative = S(server, "configFile", "serverConfig.json");
        var cfgPath     = Path.Combine(server.InstallPath, cfgRelative);
        if (File.Exists(cfgPath)) { await FixRconPasswordAsync(server, cfgPath); return; }

        if (!OwnProfileArg(server)) Directory.CreateDirectory(InstallProfileBase(server));
        var dir = Path.GetDirectoryName(cfgPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var safeName   = server.ServerName.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var pass       = (server.ServerPassword ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        var adminPass  = AdminPassword(server).Replace("\\", "\\\\").Replace("\"", "\\\"");
        var scenarioId = S(server, "scenarioId", "{ECC61978EDCC2B5A}Missions/23_Campaign.conf");

        var rconPort = GetRconPort(server);
        var json = $$"""
{
  "bindPort": {{server.ServerPort}},
  "publicPort": {{server.ServerPort}},
  "a2s": {
    "address": "0.0.0.0",
    "port": {{server.QueryPort}}
  },
  "rcon": {
    "address": "0.0.0.0",
    "port": {{rconPort}},
    "password": "{{adminPass}}",
    "permission": "admin"
  },
  "game": {
    "name": "{{safeName}}",
    "password": "{{pass}}",
    "passwordAdmin": "{{adminPass}}",
    "maxPlayers": {{server.MaxPlayers}},
    "visible": true,
    "crossPlatform": false,
    "scenarioId": "{{scenarioId}}",
    "gameProperties": {
      "fastValidation": true,
      "battlEye": true
    },
    "mods": []
  }
}
""";
        await File.WriteAllTextAsync(cfgPath, json);
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["configFile"]    = "serverConfig.json",
        ["scenarioId"]    = "{ECC61978EDCC2B5A}Missions/23_Campaign.conf",
        ["adminPassword"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "scenarioId",    Label = "Scenario ID",      FieldType = ConfigFieldType.Text,     DefaultValue = "{ECC61978EDCC2B5A}Missions/23_Campaign.conf",
                    Description = "Scenario to load on startup (from the server config)." },
            new() { Key = "adminPassword", Label = "Admin / RCON password", FieldType = ConfigFieldType.Password, DefaultValue = "",
                    Description = "Used for both in-game admin login and BattlEye RCON. Also set as the RCON password in WGS so the RCON tab can connect." },
            new() { Key = "configFile",    Label = "Config file",      FieldType = ConfigFieldType.Text,     DefaultValue = "serverConfig.json",
                    Description = "Relative path to serverConfig.json inside the install folder." },
        ]);
        return fields;
    }
}
