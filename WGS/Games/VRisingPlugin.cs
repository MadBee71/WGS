using System.IO;
using WGS.Models;

namespace WGS.Games;

public class VRisingPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "vrising";
    public override string GameName        => "V Rising";
    public override string Description     => "Vampire survival with castle building";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1829350;
    public override int    GameStoreAppId  => 1604030;
    public override string Executable      => "VRisingServer.exe";
    public override int    DefaultPort     => 9876;
    public override int    DefaultQueryPort => 9877;
    public override int    DefaultMaxPlayers => 40;
    protected override bool FilterUnityShaderNoise => true;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
    {
        var saveName = S(s, "saveName", "world1");
        return $"-batchmode -nographics " +
               $"-persistentDataPath \"{s.InstallPath}\\Saves\" " +
               $"-serverName \"{s.ServerName}\" -description \"{S(s, "description", "")}\" " +
               $"-gamePort {s.ServerPort} -queryPort {s.QueryPort} " +
               $"-maxConnectedUsers {s.MaxPlayers} -saveName {saveName}";
    }

    // V Rising has no password on its command line: it reads "Password" from ServerHostSettings.json in
    // <persistentDataPath>\Settings (made from StreamingAssets\Settings\ServerHostSettings.json when missing).
    // The other settings WGS has fields for are already passed as command-line options.
    public static string HostSettingsFile(GameServer s) => Path.Combine(s.InstallPath, "Saves", "Settings", "ServerHostSettings.json");

    // World rules (tested with dedicated server 1.1): a file in <persistentDataPath>\Settings needs only the changed
    // values, they also apply to a world that already exists, and a removed value goes back to the default. A game
    // settings preset replaces all own values; a difficulty preset replaces the values it sets itself.
    // Hosters also edit the shipped defaults; Steam would put its own version back on an update or validation.
    public override IReadOnlyList<string> OwnerFiles =>
    [
        @"VRisingServer_Data\StreamingAssets\Settings\ServerGameSettings.json",
        @"VRisingServer_Data\StreamingAssets\Settings\ServerHostSettings.json",
    ];

    public static string GameSettingsFile(GameServer s) => Path.Combine(s.InstallPath, "Saves", "Settings", "ServerGameSettings.json");

    private const string NotSet = "Not set";
    private enum Kind { Text, Flag, Whole, Number }
    private static readonly (string Key, string Json, string Label, Kind Kind, string[] Options)[] Rules =
    [
        ("vrGameMode",    "GameModeType",                  "Game mode",                  Kind.Text,   ["PvE", "PvP"]),
        ("vrClanSize",    "ClanSize",                      "Clan size",                  Kind.Whole,  []),
        ("vrCastleDamage","CastleDamageMode",              "Castle damage",              Kind.Text,   ["Never", "TimeRestricted", "Always"]),
        ("vrTeleport",    "TeleportBoundItems",            "Block teleporting with resources", Kind.Flag, ["On", "Off"]),
        ("vrContainers",  "CanLootEnemyContainers",        "Looting enemy containers",   Kind.Flag,   ["On", "Off"]),
        ("vrBloodBound",  "BloodBoundEquipment",           "Blood bound equipment",      Kind.Flag,   ["On", "Off"]),
        ("vrYield",       "MaterialYieldModifier_Global",  "Resource yield multiplier",  Kind.Number, []),
        ("vrDrops",       "DropTableModifier_General",     "Loot drop multiplier",       Kind.Number, []),
        ("vrEssence",     "BloodEssenceYieldModifier",     "Blood essence multiplier",   Kind.Number, []),
        ("vrCraft",       "CraftRateModifier",             "Crafting speed multiplier",  Kind.Number, []),
        ("vrRefine",      "RefinementRateModifier",        "Refining speed multiplier",  Kind.Number, []),
        ("vrResearch",    "ResearchCostModifier",          "Research cost multiplier",   Kind.Number, []),
        ("vrDurability",  "DurabilityDrainModifier",       "Durability loss multiplier", Kind.Number, []),
        ("vrSun",         "SunDamageModifier",             "Sun damage multiplier",      Kind.Number, []),
        ("vrDecay",       "CastleDecayRateModifier",       "Castle decay multiplier",    Kind.Number, []),
    ];

    // Shipped in VRisingServer_Data\StreamingAssets\GameSettingPresets and GameDifficultyPresets.
    private static readonly string[] Presets =
    [
        "StandardPvE", "StandardPvP", "StandardPvP_DailySiege", "StandardPvP_WeekendSiege", "StandardPvP_NoSiege",
        "SoloPvP", "DuoPvP", "TrioPvP", "HardcorePvP", "HardcoreDuoPvP", "HardcoreTrioPvP",
        "Level30PvE", "Level50PvE", "Level60PvE", "Level70PvE", "Level80PvE", "Level90PvE",
        "Level30PvP", "Level50PvP", "Level60PvP", "Level70PvP", "Level80PvP", "Level90PvP",
    ];
    private static readonly string[] Difficulties = ["Difficulty_Easy", "Difficulty_Normal", "Difficulty_Brutal"];
    // Besides the enemy strength, all three difficulty presets set these.
    private static readonly string[] SetByDifficulty = ["vrDrops", "vrDurability", "vrSun"];

    private string Chosen(GameServer s, string key)
    {
        var value = S(s, key).Trim();
        return value == NotSet ? "" : value;
    }

    private Newtonsoft.Json.Linq.JToken? RuleValue(GameServer s, string key, Kind kind)
    {
        var value = Chosen(s, key);
        if (value.Length == 0) return null;
        return kind switch
        {
            Kind.Flag   => value == "On",
            Kind.Whole  => int.TryParse(value, out var n) && n > 0 ? n : null,
            Kind.Number => WorldRules.TryNumber(value, out var d) ? d : null,
            _           => value,
        };
    }

    public override string? ValidateBeforeStart(GameServer s)
    {
        foreach (var rule in Rules)
            if (Chosen(s, rule.Key).Length > 0 && RuleValue(s, rule.Key, rule.Kind) == null)
                return $"V Rising: '{rule.Label}' must be a number, for example {(rule.Kind == Kind.Whole ? "4" : "1.5")}. Change it or leave it empty.";

        if (Rules.All(r => Chosen(s, r.Key).Length == 0)) return null;
        if (Chosen(s, "vrDifficulty").Length > 0)
        {
            var taken = Rules.Where(r => SetByDifficulty.Contains(r.Key) && Chosen(s, r.Key).Length > 0).Select(r => r.Label).ToList();
            if (taken.Count > 0)
                return $"V Rising: the difficulty preset sets these itself: {string.Join(", ", taken)}. Set the difficulty preset to 'Not set' or clear those fields.";
        }
        var preset = Chosen(s, "vrPreset");
        try
        {
            if (preset.Length == 0 && File.Exists(HostSettingsFile(s)))
                preset = (string?)WorldRules.ReadObject(HostSettingsFile(s))["GameSettingsPreset"] ?? "";
            if (File.Exists(GameSettingsFile(s))) WorldRules.ReadObject(GameSettingsFile(s));
        }
        catch (Newtonsoft.Json.JsonException ex) { return "V Rising: a settings file in Saves\\Settings is not valid JSON. " + ex.Message; }
        return preset.Length == 0 ? null
            : $"V Rising: the game settings preset '{preset}' replaces all own world rules. Set the preset to 'Not set' (and clear " +
              "GameSettingsPreset in Saves\\Settings\\ServerHostSettings.json if you set it there), or clear the world rule fields.";
    }

    private void ApplyWorldRules(GameServer s)
    {
        var preset = Chosen(s, "vrPreset");
        var difficulty = Chosen(s, "vrDifficulty");
        WorldRules.Overlay(HostSettingsFile(s), new Dictionary<string, Newtonsoft.Json.Linq.JToken?>
        {
            ["GameSettingsPreset"]   = preset.Length > 0 ? new Newtonsoft.Json.Linq.JValue(preset) : null,
            ["GameDifficultyPreset"] = difficulty.Length > 0 ? new Newtonsoft.Json.Linq.JValue(difficulty) : null,
        });
        WorldRules.Overlay(GameSettingsFile(s), Rules.ToDictionary(r => r.Json, r => RuleValue(s, r.Key, r.Kind)));
    }

    public override Task PreStartAsync(GameServer s)
    {
        ApplyPassword(s);
        ApplyWorldRules(s);
        return Task.CompletedTask;
    }

    private void ApplyPassword(GameServer s)
    {
        if (string.IsNullOrEmpty(s.ServerPassword)) return;   // keep whatever the file has
        var file = HostSettingsFile(s);
        var seed = Path.Combine(s.InstallPath, "VRisingServer_Data", "StreamingAssets", "Settings", "ServerHostSettings.json");
        var src = File.Exists(file) ? file : seed;
        if (!File.Exists(src)) return;
        Newtonsoft.Json.Linq.JObject json;
        try { json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(src)); }
        catch { return; }                                                      // unreadable: leave it alone
        json["Password"] = s.ServerPassword;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".wgs-tmp";
        File.WriteAllText(tmp, json.ToString(Newtonsoft.Json.Formatting.Indented), new System.Text.UTF8Encoding(false));
        IniEdit.BackupOnce(file);
        File.Move(tmp, file, true);
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["saveName"]    = "world1",
        ["description"] = "V Rising Dedicated Server",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "saveName",    Label = "Save name", FieldType = ConfigFieldType.Text, DefaultValue = "world1" },
            new() { Key = "description", Label = "Description",    FieldType = ConfigFieldType.Text, DefaultValue = "V Rising Dedicated Server" },
        ]);
        ConfigField Choice(string key, string label, string[] options, string description = "") => new()
        {
            Key = key, Label = label, FieldType = ConfigFieldType.Dropdown, DefaultValue = NotSet, Strict = true,
            Options = [NotSet, .. options], Description = description,
        };
        fields.Add(Choice("vrPreset", "Game settings preset", Presets,
            "A ready-made rule set. It replaces all the world rules below, so use either a preset or your own rules."));
        fields.Add(Choice("vrDifficulty", "Difficulty preset", Difficulties, "Strength of enemies and bosses. It also sets loot drops, durability loss and sun damage."));
        foreach (var rule in Rules)
            fields.Add(rule.Kind is Kind.Text or Kind.Flag
                ? Choice(rule.Key, rule.Label, rule.Options)
                : new ConfigField { Key = rule.Key, Label = rule.Label, FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = rule.Kind == Kind.Number ? "1 is the game's default. Empty = not set." : "Empty = not set." });
        return fields;
    }
}
