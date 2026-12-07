using System.IO;
using WGS.Models;

namespace WGS.Games;

public class SevenDaysToDiePlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId        => "7daystodie";
    public override string GameName      => "7 Days to Die";
    public override string Description   => "Post-apocalyptic zombie survival and base building";
    public override string Category      => "Survival";
    public override int    SteamAppId    => 294420;
    public override int    GameStoreAppId => 251570;
    public override int    WorkshopAppId  => 251570;
    public override string Executable    => "7DaysToDieServer.exe";
    public override int    DefaultPort   => 26900;
    public override int    DefaultQueryPort => 26901;
    public override int    DefaultMaxPlayers => 8;
    public override bool   HasRcon        => true;
    public override bool   SupportsOxide  => true;
    public override string? GetBroadcastCommand(string message) => $"say \"{message}\"";
    protected override bool FilterUnityShaderNoise => true;

    // ── Tick rate ────────────────────────────────────────────────────────────
    // The server writes "Time: 1.22m FPS: 20.00 Heap: ... Ply: 2 Zom: 7 ..." into its log by itself - not on an empty
    // server (seen on V 3.4), so the tick rate shows when the server writes it. Asking for it with the "mem" command
    // over telnet was tried and dropped: "mem" also runs a garbage collection that froze the server for ~270 ms.
    // The server runs at 20 FPS.
    public override TickRate? ParseTickRateLogLine(string line) =>
        TickRateParsers.SevenDaysLog(line) is { } rate && rate.Value <= 30 ? rate with { Target = 20 } : null;
    public override bool HasLogTickRate => true;

    public string ModTargetDirectory => "Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;


    public string A2SHost => "127.0.0.1";
    // The server answers Steam queries on its game port (ServerPort); the next port does not answer (tested on V 3.4).
    public int GetA2SPort(Models.GameServer server) => server.ServerPort > 0 ? server.ServerPort : DefaultPort;
    public override string BuildStartArguments(GameServer s)
        // -TerminalWindowEnabled=false: no white "Dedicated Server Console" window of its own - the console is in WGS.
        => $"-batchmode -nographics -dedicated -configfile=\"{s.InstallPath}\\serverconfig.xml\" -TerminalWindowEnabled=false";

    // Difficulty, day length and zombie speed are no longer server settings since 7 Days to Die V3 - they are all in the
    // "SandboxCode" (made on the game's New Game screen with the Copy code button).
    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["gameWorld"]   = "Navezgane",
        ["gameName"]    = "MyGame",
        ["sandboxCode"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "gameWorld",   Label = "World",        FieldType = ConfigFieldType.Dropdown, DefaultValue = "Navezgane", Options = ["Navezgane","RWG"],
                    Description = "RWG makes a random world from the seed and size in serverconfig.xml." },
            new() { Key = "gameName",    Label = "Game name",    FieldType = ConfigFieldType.Text,     DefaultValue = "MyGame",
                    Description = "The save game. Another name starts a new game; the old one stays and comes back with its name." },
            new() { Key = "sandboxCode", Label = "Sandbox code", FieldType = ConfigFieldType.Text,     DefaultValue = "",
                    Description = "Difficulty, day length, zombie speed etc. as one code: in the game open New Game, Sandbox options, set them and press Copy code. Empty = keep the code in serverconfig.xml." },
        ]);
        return fields;
    }

    // ── serverconfig.xml ─────────────────────────────────────────────────────
    // WGS never wrote it, so the port, name, password, player count and world set in WGS did not reach the server.
    // Only these properties are changed; everything else in the file (and its comments) stays as it is.
    private static readonly System.Text.RegularExpressions.Regex PropertyLine =
        new(@"(?<pre><property\s+name=""(?<name>[^""]+)""\s+value="")(?<value>[^""]*)(?<post>"")", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex XmlComment =
        new(@"<!--.*?-->", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>The property lines that are in force - not the ones inside &lt;!-- --&gt; (the file has commented-out examples).</summary>
    private static List<System.Text.RegularExpressions.Match> ActiveProperties(string text)
    {
        var comments = XmlComment.Matches(text).Select(c => (c.Index, End: c.Index + c.Length)).ToList();
        return PropertyLine.Matches(text).Where(m => !comments.Any(c => m.Index >= c.Index && m.Index < c.End)).ToList();
    }

    public static string ConfigPath(GameServer s) => Path.Combine(s.InstallPath, "serverconfig.xml");

    public override async Task PreStartAsync(GameServer server)
    {
        var path = ConfigPath(server);
        if (!File.Exists(path)) return;   // SteamCMD puts the default one in place; without it the server would not start anyway
        var raw = await File.ReadAllBytesAsync(path);
        var bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        var text = new System.Text.UTF8Encoding(false).GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));

        var active = ActiveProperties(text);
        string? Current(string name) => active.FirstOrDefault(m => m.Groups["name"].Value == name)?.Groups["value"].Value;

        // A game that already has a save keeps it: if WGS has another world/game name (e.g. WGS's old default
        // "My Game" against the file's "MyGame") and no save exists under WGS's name, the file's names are kept and
        // copied into WGS instead of quietly starting a new game.
        var fileWorld = Current("GameWorld") ?? "";
        var fileGame  = Current("GameName") ?? "";
        var world = S(server, "gameWorld", "Navezgane");
        var game  = S(server, "gameName", "MyGame");
        if ((!string.Equals(world, fileWorld, StringComparison.OrdinalIgnoreCase) || !string.Equals(game, fileGame, StringComparison.Ordinal))
            && fileWorld.Length > 0 && fileGame.Length > 0
            && Directory.Exists(Path.Combine(SavesFolder(text), fileWorld, fileGame))
            && !Directory.Exists(Path.Combine(SavesFolder(text), world, game)))
        {
            world = fileWorld;
            game  = fileGame;
            server.GameSpecificSettings["gameWorld"] = world;
            server.GameSpecificSettings["gameName"]  = game;
        }

        var values = new Dictionary<string, string>
        {
            ["ServerPort"] = server.ServerPort.ToString(),
            ["GameWorld"]  = world,
            ["GameName"]   = game,
            ["ServerPassword"] = server.ServerPassword ?? "",
        };
        var name = string.IsNullOrWhiteSpace(server.ServerName) ? server.DisplayName : server.ServerName;
        if (!string.IsNullOrWhiteSpace(name)) values["ServerName"] = name;
        if (server.MaxPlayers > 0) values["ServerMaxPlayerCount"] = server.MaxPlayers.ToString();
        var code = S(server, "sandboxCode").Trim();
        if (code.Length > 0) values["SandboxCode"] = code;

        var activeAt = active.Select(m => m.Index).ToHashSet();
        var updated = PropertyLine.Replace(text, m =>
            activeAt.Contains(m.Index) && values.TryGetValue(m.Groups["name"].Value, out var v)
                ? m.Groups["pre"].Value + System.Security.SecurityElement.Escape(v) + m.Groups["post"].Value : m.Value);
        var missing = values.Keys.Where(k => Current(k) == null).ToList();
        if (missing.Count > 0)
        {
            var end = updated.LastIndexOf("</ServerSettings>", StringComparison.OrdinalIgnoreCase);
            if (end >= 0)
                updated = updated.Insert(end, string.Concat(missing.Select(k =>
                    $"\t<property name=\"{k}\" value=\"{System.Security.SecurityElement.Escape(values[k])}\"/>\r\n")));
        }
        if (updated == text) return;

        var tmp = path + ".wgs.tmp";
        await File.WriteAllBytesAsync(tmp, [.. (bom ? new byte[] { 0xEF, 0xBB, 0xBF } : []), .. new System.Text.UTF8Encoding(false).GetBytes(updated)]);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Where the server keeps its saves: UserDataFolder\Saves when set, otherwise %APPDATA%\7DaysToDie\Saves.</summary>
    private static string SavesFolder(string configText)
    {
        var m = ActiveProperties(configText).FirstOrDefault(x => x.Groups["name"].Value == "UserDataFolder");
        var folder = m?.Groups["value"].Value ?? "";
        return folder.Length > 0 && folder != "absolute_path" && Path.IsPathRooted(folder)
            ? Path.Combine(folder, "Saves")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "7DaysToDie", "Saves");
    }
}
