using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WGS.Models;

namespace WGS.Games;

/// <summary>
/// Stormforge Dedicated Server (Steam tool 5486900, anonymous). "StormforgeServer.exe" reads settings.json next to it
/// at start and writes it back (e.g. the id of the world it created). WGS writes its own values into that file before
/// every start and leaves every other key as it is.
/// </summary>
public class StormforgePlugin : GamePluginBase
{
    public override string GameId           => "stormforge";
    public override string GameName         => "Stormforge";
    public override string Description      => "Co-op survival crafting on floating islands";
    public override string Category         => "Survival";
    public override int    SteamAppId       => 5486900;
    public override int    GameStoreAppId   => 2826790;
    public override string Executable       => "StormforgeServer.exe";
    public override int    DefaultPort      => 8017;       // UDP
    public override int    DefaultQueryPort => 8017;       // no separate query port
    public override int    DefaultMaxPlayers => 8;
    protected override bool FilterUnityShaderNoise => true;
    public override bool   UseCtrlCStop     => true;

    public static string SettingsFile(GameServer s) => Path.Combine(s.InstallPath, "settings.json");
    public static string SavesDir(GameServer s)     => Path.Combine(s.InstallPath, "Saves");

    public override string BuildStartArguments(GameServer s)
        => $"-batchmode -nographics -logFile -{(string.IsNullOrWhiteSpace(s.CustomArgs) ? "" : $" {s.CustomArgs}")}";

    public override async Task PreStartAsync(GameServer s)
    {
        var path = SettingsFile(s);
        JObject root = new();
        if (File.Exists(path))
        {
            try { root = JObject.Parse((await File.ReadAllTextAsync(path)).TrimStart('﻿')); }
            catch (JsonException ex)
            {
                // The server would rename a file it cannot read and start with defaults: say what is wrong instead.
                throw new InvalidOperationException("Stormforge: settings.json is not valid JSON, so WGS did not start the server. " +
                                                    "Fix the file (or delete it so a new one is written). " + ex.Message);
            }
            IniEdit.BackupOnce(path);
        }

        string Get(string key, string fallback)
            => s.GameSpecificSettings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

        if (s.ServerPort is > 0 and < 65536) root["port"] = s.ServerPort;
        root["serverName"] = s.ServerName ?? "";
        root["password"]   = s.ServerPassword ?? "";
        if (s.MaxPlayers > 0) root["maxPlayers"] = s.MaxPlayers;
        root["localOnly"]      = IsOn(Get("localOnly", "false"));
        root["pauseWhenEmpty"] = IsOn(Get("pauseWhenEmpty", "true"));

        if (root["worldSettings"] is not JObject world) root["worldSettings"] = world = new JObject();
        world["combatDifficulty"]       = Get("combatDifficulty", "Normal");
        world["deathPenalty"]           = Get("deathPenalty", "DropRecoverable");
        world["movingStormsDifficulty"] = Get("movingStormsDifficulty", "Normal");
        world["resourceRate"]           = Number(Get("resourceRate", "1"));
        world["enemyHealthScale"]       = Number(Get("enemyHealthScale", "1"));
        var seed = Get("seed", "");
        if (seed.Length > 0) world["seed"] = seed;

        Directory.CreateDirectory(s.InstallPath);
        var tmp = path + ".wgs.tmp";
        await File.WriteAllTextAsync(tmp, root.ToString(Formatting.Indented), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static bool IsOn(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static JValue Number(string value)
    {
        if (!double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) n = 1;
        return n == Math.Floor(n) ? new JValue((long)n) : new JValue(n);
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["combatDifficulty"]       = "Normal",
        ["deathPenalty"]           = "DropRecoverable",
        ["movingStormsDifficulty"] = "Normal",
        ["resourceRate"]           = "1",
        ["enemyHealthScale"]       = "1",
        ["seed"]                   = "",
        ["pauseWhenEmpty"]         = "true",
        ["localOnly"]              = "false",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.Add(new() { Key = "combatDifficulty", Label = "Combat difficulty", FieldType = ConfigFieldType.Dropdown, DefaultValue = "Normal",
                           Options = ["Easy", "Casual", "Normal", "Hard"] });
        fields.Add(new() { Key = "deathPenalty", Label = "Death penalty", FieldType = ConfigFieldType.Dropdown, DefaultValue = "DropRecoverable",
                           Options = ["KeepAll", "DropRecoverable", "LoseAll"] });
        fields.Add(new() { Key = "movingStormsDifficulty", Label = "Moving storms", FieldType = ConfigFieldType.Dropdown, DefaultValue = "Normal",
                           Options = ["Off", "Easy", "Normal", "Hard"] });
        fields.Add(new() { Key = "resourceRate", Label = "Resource rate", FieldType = ConfigFieldType.Dropdown, DefaultValue = "1",
                           Options = ["0.5", "1", "1.5", "2", "3"] });
        fields.Add(new() { Key = "enemyHealthScale", Label = "Enemy health", FieldType = ConfigFieldType.Dropdown, DefaultValue = "1",
                           Options = ["0.5", "0.75", "1", "1.25", "1.5"] });
        fields.Add(new() { Key = "seed", Label = "World seed (new worlds)", FieldType = ConfigFieldType.Text, DefaultValue = "",
                           Description = "Used only when a new world is created. Leave empty for a random one." });
        fields.Add(new() { Key = "pauseWhenEmpty", Label = "Pause when empty", FieldType = ConfigFieldType.Toggle, DefaultValue = "true" });
        fields.Add(new() { Key = "localOnly", Label = "Local only (this PC)", FieldType = ConfigFieldType.Toggle, DefaultValue = "false",
                           Description = "On: only players on this PC can connect." });
        return fields;
    }
}
