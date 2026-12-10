using System.IO;
using WGS.Models;
using WGS.Services;

namespace WGS.Games;

public class DayZPlugin : GamePluginBase, IWorkshopPlugin, IWipePlugin, IA2SQueryPlugin
{
    public override string GameId           => "dayz";
    public override string GameName         => "DayZ";
    public override string Description      => "Post-apocalyptic open-world zombie survival";
    public override string Category         => "Survival";
    public override int    SteamAppId       => 223350;
    public override int    GameStoreAppId   => 221100;
    public override int    WorkshopAppId    => 221100;
    public override string Executable       => "DayZServer_x64.exe";
    public override int    DefaultPort      => 2302;
    public override int    DefaultQueryPort => 2303;
    public override int    DefaultMaxPlayers => 60;
    public override bool   HasRcon          => true;
    public override bool   RequiresSteamLogin => true;
    // BattlEye RCON global broadcast (-1 = all players)
    public override string? GetBroadcastCommand(string message) => $"say -1 \"{message}\"";

    // IWorkshopPlugin
    public string ModTargetDirectory => string.Empty;

    public Task OnModDownloadedAsync(string serverInstallPath, string workshopItemPath, ulong modId, string modName)
        => GroupAHelper.OnModDownloadedAsync(serverInstallPath, workshopItemPath, modId);

    public Task OnModRemovedAsync(string serverInstallPath, string workshopItemPath, ulong modId, string modName)
        => GroupAHelper.OnModRemovedAsync(serverInstallPath, workshopItemPath, modId);

    public string BuildModArguments(IReadOnlyList<ulong> activeModIds, string serverInstallPath)
        => GroupAHelper.BuildModArguments(activeModIds);


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
    {
        var cfg      = S(s, "configFile", "serverDZ.cfg");
        var profiles = S(s, "profiles", "profiles");

        var args = $"-config={cfg} -port={s.ServerPort} " +
                   $"-profiles=\"{s.InstallPath}\\{profiles}\" " +
                   $"-dologs -adminlog -freezecheck";

        var workshopMods = S(s, "__wgsWorkshopMods", ""); // set by ServerViewModel before start
        var manualMods   = S(s, "mods", "");
        var allMods = string.Join(";", new[] { workshopMods, manualMods }.Where(m => !string.IsNullOrWhiteSpace(m)));
        if (!string.IsNullOrWhiteSpace(allMods))
            args += $" \"-mod={allMods}\"";

        return args;
    }

    // IWipePlugin — DayZ stores map data in the profiles folder
    public IEnumerable<string> GetMapWipePaths(GameServer server)
    {
        var profiles = server.GameSpecificSettings.TryGetValue("profiles", out var p) ? p : "profiles";
        // storage_* directories hold player/world state; *.db files hold persistence
        return [$@"{profiles}\storage_1\*",
                $@"{profiles}\*.db"];
    }

    public IEnumerable<string> GetFullWipePaths(GameServer server) => GetMapWipePaths(server);

    // Name, password and player limit are written into the server's own config file (serverDZ.cfg by default). Each is a
    // line like  hostname = "name";  - only those three values are replaced and everything else, comments included, stays.
    // An empty password field leaves a password already in the file alone. Needs the DayZ server files, which only
    // download with a Steam account that owns the game, so this has been checked against the file format only.
    public override Task PreStartAsync(GameServer s)
    {
        var cfg = S(s, "configFile", "serverDZ.cfg");
        var file = Path.IsPathRooted(cfg) ? cfg : Path.Combine(s.InstallPath, cfg);
        if (!File.Exists(file)) return Task.CompletedTask;
        var text = File.ReadAllText(file);
        var name = (string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName).Replace("\r", "").Replace("\n", "").Replace("\"", "'");
        text = SetCfgValue(text, "hostname", $"\"{name}\"");
        text = SetCfgValue(text, "maxPlayers", Math.Max(1, s.MaxPlayers).ToString());
        if (!string.IsNullOrEmpty(s.ServerPassword))
            text = SetCfgValue(text, "password", $"\"{s.ServerPassword.Replace("\r", "").Replace("\n", "").Replace("\"", "'")}\"");
        var tmp = file + ".wgs-tmp";
        File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
        IniEdit.BackupOnce(file);
        File.Move(tmp, file, true);
        return Task.CompletedTask;
    }

    // Replaces the value of "key = value;" (first match at the start of a line); the text after the semicolon stays.
    public static string SetCfgValue(string text, string key, string value)
        => new System.Text.RegularExpressions.Regex(
                @"^([ \t]*" + System.Text.RegularExpressions.Regex.Escape(key) + @"[ \t]*=[ \t]*)(""[^""]*""|[^;\r\n]*?)([ \t]*;)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline)
            .Replace(text, m => m.Groups[1].Value + value + m.Groups[3].Value, 1);

    public override string? GetStopCommand(GameServer server) => "#shutdown";

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["configFile"] = "serverDZ.cfg",
        ["profiles"]   = "profiles",
        ["mods"]       = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "configFile", Label = "Config file",                         FieldType = ConfigFieldType.Text, DefaultValue = "serverDZ.cfg" },
            new() { Key = "profiles",   Label = "Profiles folder (logs & saves)",      FieldType = ConfigFieldType.Text, DefaultValue = "profiles" },
            new() { Key = "mods",       Label = "Extra mods (manual, ;-sep)",          FieldType = ConfigFieldType.Text, DefaultValue = "" },
        ]);
        return fields;
    }
}
