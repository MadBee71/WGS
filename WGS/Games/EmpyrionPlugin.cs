using System.IO;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

public class EmpyrionPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId           => "empyrion";
    public override string GameName         => "Empyrion - Galactic Survival";
    public override string Description      => "Space survival with building, exploration and multiplayer";
    public override string Category         => "Survival";
    public override int    SteamAppId       => 530870;
    public override int    GameStoreAppId   => 383120;
    public override int    WorkshopAppId   => 383120;

    public string ModTargetDirectory => @"Content/Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    // EmpyrionLauncher.exe only starts the server as a background process and exits (WGS then saw a stopped
    // server), and it does not know the -startDedicated/-GameName/-port options that were passed to it: they
    // stopped it with "file not found". The launcher's own -startDedi runs this exe, which WGS now starts itself.
    public override string Executable       => @"DedicatedServer\EmpyrionDedicated.exe";
    public override string? GetWorkingDirectory(GameServer server) => server.InstallPath;
    public override int    DefaultPort      => 30000;
    public override int    DefaultQueryPort => 30001;
    public override int    DefaultMaxPlayers => 8;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    // "-logFile -" sends the server log to the console. The server reads its settings from dedicated.yaml
    // (it has no command-line options for them), so WGS writes the port, name, player limit, password and
    // save name there before each start; everything else in the file stays as the user set it.
    public override string BuildStartArguments(GameServer s) => "-batchmode -nographics -logFile - -dedicated dedicated.yaml";

    public override Task PreStartAsync(GameServer s)
    {
        var path = Path.Combine(s.InstallPath, "dedicated.yaml");
        if (!File.Exists(path)) return Task.CompletedTask;
        var lines = File.ReadAllLines(path).ToList();
        SetYaml(lines, "ServerConfig", "Srv_Port", s.ServerPort.ToString());
        SetYaml(lines, "ServerConfig", "Srv_Name", Quote(string.IsNullOrWhiteSpace(s.ServerName) ? "Empyrion Server" : s.ServerName));
        SetYaml(lines, "ServerConfig", "Srv_MaxPlayers", s.MaxPlayers.ToString());
        var pass = s.ServerPassword ?? "";
        SetYaml(lines, "ServerConfig", "Srv_Password", pass.Length > 0 ? Quote(pass) : null);
        SetYaml(lines, "GameConfig", "GameName", Quote(S(s, "saveName", "MyGame")));
        File.WriteAllLines(path, lines);
        return Task.CompletedTask;
    }

    private static string Quote(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Sets "key: value" inside a top-level section (or comments the key out when value is null).
    /// A commented-out "# key:" line is reused, otherwise the key is added at the start of the section.</summary>
    private static void SetYaml(List<string> lines, string section, string key, string? value)
    {
        var start = lines.FindIndex(l => l.TrimEnd() == section + ":");
        if (start < 0) { if (value == null) return; lines.Add(section + ":"); start = lines.Count - 1; }
        var end = lines.FindIndex(start + 1, l => l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.StartsWith("#"));
        if (end < 0) end = lines.Count;
        var active = new Regex($@"^\s+{Regex.Escape(key)}\s*:");
        var commented = new Regex($@"^\s+#\s*{Regex.Escape(key)}\s*:");
        for (var i = start + 1; i < end; i++)
            if (active.IsMatch(lines[i]))
            {
                if (value == null) lines[i] = "    # " + lines[i].TrimStart();
                else lines[i] = $"    {key}: {value}";
                return;
            }
        if (value == null) return;
        for (var i = start + 1; i < end; i++)
            if (commented.IsMatch(lines[i])) { lines[i] = $"    {key}: {value}"; return; }
        lines.Insert(start + 1, $"    {key}: {value}");
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["saveName"] = "MyGame",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "saveName", Label = "Save name", FieldType = ConfigFieldType.Text, DefaultValue = "MyGame" },
        ]);
        return fields;
    }
}
