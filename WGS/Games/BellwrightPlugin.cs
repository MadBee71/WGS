using System.IO;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

/// <summary>
/// Bellwright dedicated server (Steam tool app 4664430, free, downloads anonymously; the game is app 1812450).
/// An Unreal Engine server that takes its settings on the command line (found in the server binary and checked by
/// running build 27248521): -ServerName=, -ServerPassword=, -port= (UDP, SteamSockets, default 7777), -SaveFile= (the world;
/// saves are written to Bellwright\Saved\SaveGames), -ServerFpsCap=, -NoPauseWhenEmpty. The server has no documented
/// player-limit setting, no query port and no console command found; Ctrl+C is used to stop it.
/// </summary>
public class BellwrightPlugin : GamePluginBase
{
    public override string GameId          => "bellwright";
    public override string GameName        => "Bellwright";
    public override string Description     => "Medieval survival and village building with co-op";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 4664430;
    public override int    GameStoreAppId  => 1812450;
    public override bool   RequiresSteamLogin => false;     // anonymous download works (checked 10.12.2026)
    // The server binary itself, not the BellwrightServer.exe launcher next to it (which starts it as a child process).
    public override string Executable      => @"Bellwright\Binaries\Win64\BellwrightServer-Win64-Shipping.exe";
    public override int    DefaultPort     => 7777;         // UDP
    public override int    DefaultQueryPort => 7777;        // no query port: same as the game port, so no extra rule is made
    public override int    DefaultMaxPlayers => 4;

    public override bool UseCtrlCStop => true;
    public override int  CtrlCStopTimeoutSeconds => 90;

    public static string SaveGamesDir(GameServer s) => Path.Combine(s.InstallPath, "Bellwright", "Saved", "SaveGames");

    private static readonly Regex WorldRx = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,39}$", RegexOptions.Compiled);

    private static string Val(GameServer s, string key, string fallback)
        => s.GameSpecificSettings.TryGetValue(key, out var v) ? v : fallback;

    private static string World(GameServer s)
    {
        var w = Val(s, "worldName", "World").Trim();
        return w.Length == 0 ? "World" : w;
    }

    public override string? ValidateBeforeStart(GameServer s)
    {
        if (!WorldRx.IsMatch(World(s)))
            return "Bellwright: the world name may use letters, digits, '_' and '-' only (at most 40 characters).";
        return null;
    }

    private static string Quote(string v) => "\"" + v.Replace("\"", "") + "\"";

    public override string BuildStartArguments(GameServer s)
    {
        var args = new List<string> { "-log" };
        var name = string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName;
        if (!string.IsNullOrWhiteSpace(name)) args.Add("-ServerName=" + Quote(name.Trim()));
        if (!string.IsNullOrEmpty(s.ServerPassword)) args.Add("-ServerPassword=" + Quote(s.ServerPassword));
        if (s.ServerPort is > 0 and < 65536) args.Add($"-port={s.ServerPort}");
        args.Add("-SaveFile=" + World(s));
        if (int.TryParse(Val(s, "fpsCap", "0"), out var fps) && fps > 0) args.Add($"-ServerFpsCap={fps}");
        if (Val(s, "keepRunningWhenEmpty", "false") == "true") args.Add("-NoPauseWhenEmpty");
        var extra = Val(s, "extraArgs", "").Trim();
        if (extra.Length > 0) args.Add(extra);
        return string.Join(" ", args);
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldName"]            = "World",
        ["fpsCap"]               = "0",
        ["keepRunningWhenEmpty"] = "false",
        ["extraArgs"]            = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.RemoveAll(f => f.Key == "maxPlayers");   // the server has no player-limit setting that WGS could pass
        fields.Add(new()
        {
            Key = "worldName", Label = "World (save name)", FieldType = ConfigFieldType.Text, DefaultValue = "World",
            Description = "The save the server loads, or creates when it does not exist yet. Another name starts another world " +
                          "(the old one stays in Bellwright\\Saved\\SaveGames). Letters, digits, '_' and '-' only.",
        });
        fields.Add(new()
        {
            Key = "fpsCap", Label = "Server FPS cap", FieldType = ConfigFieldType.Number, DefaultValue = "0", Min = 0, Max = 240,
            Description = "0 = the server's own default.",
        });
        fields.Add(new()
        {
            Key = "keepRunningWhenEmpty", Label = "Keep the world running when empty", FieldType = ConfigFieldType.Toggle, DefaultValue = "false",
            Description = "By default the server saves and pauses the world when nobody has been connected for a while, until someone joins again.",
        });
        fields.Add(new()
        {
            Key = "extraArgs", Label = "Extra arguments", FieldType = ConfigFieldType.Text, DefaultValue = "",
            Description = "Added to the end of the command line, for example -PingPort=7778.",
        });
        return fields;
    }
}
