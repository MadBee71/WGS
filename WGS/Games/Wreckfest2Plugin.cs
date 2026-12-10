using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WGS.Models;

namespace WGS.Games;

public class Wreckfest2Plugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId        => "wreckfest2";
    public override string GameName      => "Wreckfest 2";
    public override string Description   => "Next-generation demolition derby and contact racing";
    public override string Category      => "Racing";
    public override int    SteamAppId    => 3519390;
    public override int    GameStoreAppId => 1203190;
    public override string Executable    => "Wreckfest2.exe";
    public override bool   RequiresSteamLogin    => false;   // the server (app 3519390) downloads anonymously - checked 10.12.2026
    public override bool   UseNativeConsole      => true;
    public override int    SteamClientAppId   => 1203190;
    public override int    DefaultPort        => 30100;
    public override int    DefaultQueryPort   => 27020;
    public override int    DefaultSteamPort   => 30200;
    public override int    DefaultMaxPlayers  => 16;

    // Save folder, always directly inside this server's own InstallPath — one per server,
    // no collision even if two Wreckfest 2 servers share a parent game folder.
    private const string SaveDirName = "Saves";
    private static string SavePath(GameServer s)
        => Path.Combine(s.InstallPath.TrimEnd('\\', '/'), SaveDirName);

    // Pre-fix versions used the PARENT of InstallPath, which every server under the same game folder
    // shares — so multiple Wreckfest 2 servers all wrote to (and overwrote) the same "Saves" folder.
    private static string LegacySharedSavePath(GameServer s)
        => Path.Combine(Path.GetDirectoryName(s.InstallPath.TrimEnd('\\', '/'))!, "Saves")
               .Replace(" ", "_");

    // One-time migration: if this server has no per-server Saves folder yet but the old shared one
    // has data, copy it in so existing config/admin list isn't lost. Never deletes the old copy.
    private static void MigrateLegacySaveDataIfNeeded(GameServer s)
    {
        var newPath = SavePath(s);
        var oldPath = LegacySharedSavePath(s);
        if (Directory.Exists(newPath) || !Directory.Exists(oldPath)) return;

        Directory.CreateDirectory(newPath);
        foreach (var file in Directory.GetFiles(oldPath))
        {
            try { File.Copy(file, Path.Combine(newPath, Path.GetFileName(file)), overwrite: false); }
            catch { }
        }
    }

    // The game always loads server_cup_config.ccnl from {InstallPath}\save\ regardless of --save-dir.
    private static string GameNativeSavePath(GameServer s)
        => Path.Combine(s.InstallPath.TrimEnd('\\', '/'), "save");


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    // Relative, not the absolute SavePath: the process's WorkingDirectory is always this server's
    // own InstallPath (see ServerManagerService), so a bare relative name resolves to InstallPath\Saves
    // with zero spaces in the argument itself — sidesteps Bugbear's parser choking on spaces even when
    // quoted, without requiring the install folder name to be space-free.
    public override string BuildStartArguments(GameServer s)
        => $"--server --save-dir={SaveDirName}";

    // Like Wreckfest 1, no known stdin stop command, RCON, or REST API to shut down through — Stop
    // always falls straight through to a hard kill. A GetStopCommand("shutdown") used to sit here,
    // but UseNativeConsole=true above means WGS never writes to stdin for this game (see
    // ServerManagerService.StopAsync), so it could never actually fire — dead, misleading code
    // that made Stop look graceful when it wasn't. Removed rather than left in place.

    // Write server_config.scnf and server_privilege.sprv before start
    public override async Task PreStartAsync(GameServer server)
    {
        var password    = S(server, "password", "");
        var adminId     = S(server, "adminSteamId", "");
        var botCount    = int.TryParse(S(server, "botCount", "0"), out var b) ? b : 0;
        var carType     = S(server, "carType", "");
        var savePath    = SavePath(server);

        MigrateLegacySaveDataIfNeeded(server);
        Directory.CreateDirectory(savePath);

        // The event loop (the rotation of tracks, modes, laps, bots ...) is a file the game makes itself. WGS's own
        // settings are applied to a copy of it, "wgs_loop", which the server is then told to use.
        var loopName = BuildEventLoop(server, savePath, botCount, carType);

        // --- server_config.scnf ---
        var cfgPath = Path.Combine(savePath, "server_config.scnf");
        JsonObject root = new();
        if (File.Exists(cfgPath))
        {
            try { root = JsonNode.Parse(await File.ReadAllTextAsync(cfgPath))?.AsObject() ?? new(); }
            catch { }
        }

        var carRestrictionJson = string.IsNullOrWhiteSpace(carType) ? "[]" :
            $$"""
[{ "allowed car type": "{{carType}}", "flags": "" }]
""".Trim();

        if (root.Count == 0)
        {
            var json = $$"""
{
    "net server config": [
        {
            "name": "{{server.ServerName}}",
            "description": "Dedicated server managed by WGS",
            "password": "{{password}}",
            "log file name": "",
            "game port": {{server.ServerPort}}
        }
    ],
    "game server config": [
        {
            "cup list": "",
            "event loop name": "{{loopName}}",
            "countdown time": 100000,
            "voting time": 20000,
            "flags": "idle kicker disabled",
            "auto ban report limits": [{ "censor report limit": 4, "silence report limit": 8, "suspend report limit": 12 }],
            "server ban durations":   [{ "censor duration": 1440, "silence duration": 1440, "suspend duration": 525600 }],
            "admin ban durations":    [{ "censor duration": 1440, "silence duration": 1440, "suspend duration": 525600 }],
            "default ban durations":  [{ "censor duration": 1440, "silence duration": 1440, "suspend duration": 525600 }]
        }
    ]
}
""";
            await File.WriteAllTextAsync(cfgPath, json);
        }
        else
        {
            // Update WGS-managed fields — preserves user customizations
            var net = root["net server config"]?.AsArray()?[0]?.AsObject();
            if (net != null)
            {
                net["name"]      = server.ServerName;
                net["password"]  = password;
                net["game port"] = server.ServerPort;
            }
            var gs = root["game server config"]?.AsArray()?[0]?.AsObject();
            if (gs != null)
            {
                gs["event loop name"] = loopName;
                gs.Remove("default event");
            }
            await File.WriteAllTextAsync(cfgPath,
                root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        // --- server_privilege.sprv (only if admin SteamID configured, only on first run) ---
        if (!string.IsNullOrWhiteSpace(adminId) && long.TryParse(adminId, out var steamId))
        {
            var prvPath = Path.Combine(savePath, "server_privilege.sprv");
            if (!File.Exists(prvPath))
            {
                var sprv = $$"""
{
    "bbmeta": "sprv v0 n1",
    "roles": [
        {
            "bbmeta": "ssrl v0 n1",
            "platform id": {{steamId}},
            "role": "admin"
        }
    ],
    "bans": []
}
""";
                await File.WriteAllTextAsync(prvPath, sprv);
            }
        }

        // --- server_cup_config.ccnl (game loads this from {InstallPath}\save\, not from --save-dir) ---
        var nativeSavePath = GameNativeSavePath(server);
        Directory.CreateDirectory(nativeSavePath);
        var cupPath = Path.Combine(nativeSavePath, "server_cup_config.ccnl");
        if (!File.Exists(cupPath))
        {
            var carRestrCup = string.IsNullOrWhiteSpace(carType) ? "[]" :
                $"[{{\"allowed car type\":\"{carType}\",\"flags\":\"\"}}]";
            var cup = $$"""
{
    "cups": [
        {
            "race settings": [
                {
                    "point distribution": "30;27;25;20;19;18;17;16;15;14;13;12;11;10;9;8;7;6;5;4;3;2;1;0",
                    "flags": "",
                    "start order": "random",
                    "points for best lap time": 0,
                    "points for highest score": 0,
                    "last race multiplier": 1
                }
            ],
            "event loop": "",
            "cup name": "{{server.ServerName}}",
            "cup description": "Managed by WGS",
            "icon": "",
            "car restriction": {{carRestrCup}}
        }
    ]
}
""";
            await File.WriteAllTextAsync(cupPath, cup);
        }
    }


    // ── Event loop ───────────────────────────────────────────────────────────
    // Saves\default_loop.becl is written by the game on the first start: { "events": [ { "level": [ { "level id",
    // "weather path", "ai set path", "game mode id" } ], "rules": [ { "laps", "time limit", "max number of participants",
    // "vehicle damage id", ... } ], "car restriction": [], "bot count": 8 }, ... ] }. The server is told which loop to use
    // by "event loop name" (a file name without .becl in the save folder - checked on build 0.384373: a "wgs_loop.becl" is
    // loaded as 'wgs_loop'). Game modes and damage ids in the current build: bangerrace, demolitionderby, suiciderace,
    // gauntlet, waypointrace / normal, realistic, wrecker (data\property\settings\damage).
    private const string LoopFileName = "wgs_loop";

    public static readonly string[] GameModes = ["bangerrace", "demolitionderby", "suiciderace", "gauntlet", "waypointrace"];

    private static string Val(GameServer s, string key, string fallback)
        => s.GameSpecificSettings.TryGetValue(key, out var v) ? v : fallback;

    private static JObject? LevelOf(JObject e) => (e["level"] as JArray)?.FirstOrDefault() as JObject;
    private static JObject? RulesOf(JObject e) => (e["rules"] as JArray)?.FirstOrDefault() as JObject;

    /// <summary>Writes Saves\wgs_loop.becl from the game's own default_loop.becl with WGS's settings applied and returns the
    /// loop name for server_config.scnf. Before the game has made default_loop.becl (first start) or when it cannot be read,
    /// the game's own loop is used unchanged.</summary>
    private static string BuildEventLoop(GameServer server, string savePath, int botCount, string carType)
    {
        const string gameLoop = "default_loop";
        var basePath = Path.Combine(savePath, gameLoop + ".becl");
        if (!File.Exists(basePath)) return gameLoop;

        JObject root;
        try { root = JObject.Parse(File.ReadAllText(basePath).TrimStart('\uFEFF')); }
        catch { return gameLoop; }
        if (root["events"] is not JArray src) return gameLoop;
        var events = src.OfType<JObject>().Select(e => (JObject)e.DeepClone()).ToList();
        if (events.Count == 0) return gameLoop;

        // Only the events of one game mode (ignored when none of the events has it).
        var mode = Val(server, "loopMode", "").Trim();
        if (mode.Length > 0)
        {
            var only = events.Where(e => string.Equals((string?)LevelOf(e)?["game mode id"], mode, StringComparison.OrdinalIgnoreCase)).ToList();
            if (only.Count > 0) events = only;
        }

        // Start with this track: the list is turned so that it comes first, the order stays the same after it.
        var start = Val(server, "loopStartLevel", "").Trim();
        if (start.Length > 0)
        {
            var i = events.FindIndex(e => string.Equals((string?)LevelOf(e)?["level id"], start, StringComparison.OrdinalIgnoreCase));
            if (i > 0) events = [.. events.Skip(i), .. events.Take(i)];
        }

        int.TryParse(Val(server, "loopLaps", "0"), out var laps);
        var damage  = Val(server, "loopDamage", "").Trim();
        var weather = Val(server, "loopWeather", "").Trim();
        var maxPlayers = server.MaxPlayers > 0 ? Math.Clamp(server.MaxPlayers, 1, 24) : 0;

        foreach (var e in events)
        {
            var level = LevelOf(e);
            var rules = RulesOf(e);

            // Loops the game made on older builds name the AI set "career/..."; the current build looks in "runtime/career/..."
            // and answers every event with "Invalid AI set path".
            if (level?["ai set path"] is JValue { Type: JTokenType.String } ai && ((string?)ai)?.StartsWith("career/", StringComparison.OrdinalIgnoreCase) == true)
                level["ai set path"] = "runtime/" + (string)ai!;

            if (weather.Length > 0 && level != null) level["weather path"] = weather;
            if (rules != null)
            {
                if (laps > 0) rules["laps"] = laps;
                if (damage.Length > 0) rules["vehicle damage id"] = damage;
                if (maxPlayers > 0) rules["max number of participants"] = maxPlayers;
            }
            e["bot count"] = Math.Max(0, botCount);
            if (carType.Length > 0)
                e["car restriction"] = new JArray(new JObject { ["allowed car type"] = carType, ["flags"] = "" });
        }

        var path = Path.Combine(savePath, LoopFileName + ".becl");
        var tmp = path + ".wgs.tmp";
        File.WriteAllText(tmp, new JObject { ["events"] = new JArray(events) }.ToString(Formatting.Indented), new System.Text.UTF8Encoding(false));
        IniEdit.BackupOnce(path);
        File.Move(tmp, path, overwrite: true);
        return LoopFileName;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["password"]        = "",
        ["adminSteamId"]    = "",
        ["loopLaps"]        = "0",
        ["loopMode"]        = "",
        ["loopDamage"]      = "",
        ["loopStartLevel"]  = "",
        ["loopWeather"]     = "",
        ["botCount"]        = "0",
        ["carType"]         = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "password",        Label = "Server password", FieldType = ConfigFieldType.Text,     DefaultValue = "" },
            new() { Key = "adminSteamId",    Label = "Admin Steam ID",  FieldType = ConfigFieldType.Text,     DefaultValue = "" },
            new() { Key = "loopLaps",        Label = "Laps (all events)", FieldType = ConfigFieldType.Slider,   DefaultValue = "0", Min = 0, Max = 20,
                    Description = "0 = every event keeps its own number of laps." },
            new() { Key = "loopMode",        Label = "Only this game mode", FieldType = ConfigFieldType.Dropdown, DefaultValue = "",
                    Options = ["", "bangerrace", "demolitionderby", "suiciderace", "gauntlet", "waypointrace"],
                    Description = "Empty = all modes. Only the events of this mode are played (all events if the loop has none)." },
            new() { Key = "loopDamage",      Label = "Vehicle damage",    FieldType = ConfigFieldType.Dropdown, DefaultValue = "",
                    Options = ["", "normal", "realistic", "wrecker"],
                    Description = "Empty = every event keeps its own setting." },
            new() { Key = "carType",         Label = "Car restriction",  FieldType = ConfigFieldType.Dropdown, DefaultValue = "",
                    Options = ["", "car01", "car02", "car03", "car04", "car05", "car05_half", "car06", "car07", "car08",
                               "car09", "car10", "car11", "car12", "car13", "car14", "motorhome", "school_bus", "car15", "car16"] },
            new() { Key = "loopStartLevel",  Label = "First track",       FieldType = ConfigFieldType.Text,     DefaultValue = "",
                    Description = "Track id, for example track02_1. Empty = the game's own order. The rotation starts here and goes on in the same order." },
            new() { Key = "loopWeather",     Label = "Weather path (all events)", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "For example data/property/weather/sandpit_cloudy_2_b.weat. Empty = every track keeps its own weather." },
            new() { Key = "botCount",        Label = "Bot count",       FieldType = ConfigFieldType.Slider,   DefaultValue = "0", Min = 0, Max = 24,
                    Description = "Bots in every event. 0 = none." },
        ]);
        return fields;
    }
}
