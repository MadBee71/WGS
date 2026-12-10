using System.IO;
using WGS.Models;

namespace WGS.Games;

public class STNPlugin : GamePluginBase, IWorkshopPlugin
{
    public override string GameId        => "stn";
    public override string GameName      => "Survive the Nights";
    public override string Description   => "Co-op zombie survival, fortification and scavenging";
    public override string Category      => "Survival";
    public override int    SteamAppId    => 1502300;
    public override int    GameStoreAppId => 541300;
    public override int    WorkshopAppId   => 1502300;

    public string ModTargetDirectory => @"Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable    => "STN_Dedicated_Server.exe";
    public override int    DefaultPort   => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 16;
    protected override bool FilterUnityShaderNoise => true;

    // Checked against the server files (build of 10.12.2026): the server reads its command line as separate words
    // ("-port 7795", not "-Port=7795"), and name, password, day length and PvP come from Config\ServerConfig.txt.
    public override string BuildStartArguments(GameServer s)
        => $"-batchmode -nographics -port {s.ServerPort} -query {s.QueryPort} -maxconnections {Math.Max(1, s.MaxPlayers)}";

    public static string ConfigDir(GameServer s) => Path.Combine(s.InstallPath, "Config");
    public static string ConfigFile(GameServer s) => Path.Combine(ConfigDir(s), "ServerConfig.txt");

    public override Task PreStartAsync(GameServer s)
    {
        var file = ConfigFile(s);
        // The game makes the Config folder from its template on the first start; do it now so the password is
        // already in place when the server first opens.
        if (!File.Exists(file))
        {
            var template = Path.Combine(s.InstallPath, "STN_Dedicated_Server_Data", "StreamingAssets", "Config_Template");
            if (!Directory.Exists(template)) return Task.CompletedTask;
            if (!Directory.Exists(ConfigDir(s))) CopyDir(template, ConfigDir(s));
            else File.Copy(Path.Combine(template, "ServerConfig.txt"), file, false);
        }
        var lines = File.ReadAllLines(file).ToList();
        var name = IniEdit.Clean(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName).Replace("\"", "'");
        SetKey(lines, "ServerName", $"\"{name}\"");
        // Written only when set here, so a password already in the file is not wiped by an empty field.
        if (!string.IsNullOrEmpty(s.ServerPassword)) SetKey(lines, "serverPassword", IniEdit.Clean(s.ServerPassword));
        SetKey(lines, "ServerPort", s.ServerPort.ToString());
        SetKey(lines, "QueryPort", s.QueryPort.ToString());
        if (int.TryParse(S(s, "dayLength", "45"), out var day) && day > 0) SetKey(lines, "DayCycleInMinutes", day.ToString());
        SetKey(lines, "pvpDisabled", S(s, "pvp", "true") == "true" ? "False" : "True");
        var tmp = file + ".wgs-tmp";
        File.WriteAllText(tmp, string.Join(Environment.NewLine, lines) + Environment.NewLine, new System.Text.UTF8Encoding(false));
        IniEdit.BackupOnce(file);
        File.Move(tmp, file, true);
        return Task.CompletedTask;
    }

    private static void SetKey(List<string> lines, string key, string value)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith("//")) continue;
            var eq = t.IndexOf('=');
            if (eq > 0 && t[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { lines[i] = $"{key}={value}"; return; }
        }
        lines.Add($"{key}={value}");
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["dayLength"]  = "45",
        ["pvp"]        = "true",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "dayLength", Label = "Day length (min)", FieldType = ConfigFieldType.Slider,  DefaultValue = "45",   Min = 10, Max = 120 },
            new() { Key = "pvp",       Label = "PvP enabled",     FieldType = ConfigFieldType.Toggle,  DefaultValue = "true" },
        ]);
        return fields;
    }
}
