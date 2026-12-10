using System.IO;
using WGS.Models;

namespace WGS.Games;

public class UnturnedPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "unturned";
    public override string GameName        => "Unturned";
    public override string Description     => "Free-to-play zombie survival with crafting and building";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1110390;
    public override int    GameStoreAppId  => 304930;
    public override int    WorkshopAppId   => 304930;

    public string ModTargetDirectory => @"Modules";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => "Unturned.exe";
    public override int    DefaultPort     => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 24;
    public override bool   HasRcon         => true;

    protected override bool FilterUnityShaderNoise => true;

    // Stop: typing "Shutdown" or "/Shutdown" into the server's input does nothing when WGS starts it (checked on a fully
    // loaded server, both spellings, 90 s each), so no stop command is sent. Ctrl+C makes the server save ("Saving during
    // server shutdown" in its log) and exit within a second or two. Unturned has no native RCON protocol — HasRcon above
    // only becomes meaningful once the third-party RocketMod plugin is installed.
    public override bool UseCtrlCStop => true;
    public override int  CtrlCStopTimeoutSeconds => 90;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
    {
        var identity = S(s, "identity", "MyServer");
        return $"-nographics -batchmode \"+InternetServer/{identity}\"";
    }

    // The game's startup commands live in Servers\<folder>\Server\Commands.dat, one "Command value" per line (the game's own
    // ExampleServer.bat describes it). Command-line "-Port/..." options were tried and the server ignored them
    // (log: Did not match "Port/..."; it kept port 27016), so WGS writes the file instead and keeps its other lines.
    public static string CommandsFile(GameServer s)
        => Path.Combine(s.InstallPath, "Servers", S0(s, "identity", "MyServer"), "Server", "Commands.dat");

    private static string S0(GameServer s, string key, string fallback)
        => s.GameSpecificSettings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;

    public override Task PreStartAsync(GameServer s)
    {
        var file = CommandsFile(s);
        var lines = File.Exists(file) ? File.ReadAllLines(file).ToList() : [];
        void Set(string cmd, string value)
        {
            lines.RemoveAll(l => l.TrimStart().StartsWith(cmd + " ", StringComparison.OrdinalIgnoreCase) || l.Trim().Equals(cmd, StringComparison.OrdinalIgnoreCase));
            lines.Add($"{cmd} {value.Replace("\r", "").Replace("\n", " ")}");
        }
        Set("Port", s.ServerPort.ToString());
        var name = string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName;
        if (!string.IsNullOrWhiteSpace(name)) Set("Name", name.Trim());
        Set("MaxPlayers", Math.Max(1, s.MaxPlayers).ToString());
        // A password is written only when one is set here, so one already in the file is not wiped by an empty field.
        if (!string.IsNullOrEmpty(s.ServerPassword)) Set("Password", s.ServerPassword);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".wgs-tmp";
        File.WriteAllText(tmp, string.Join(Environment.NewLine, lines) + Environment.NewLine, new System.Text.UTF8Encoding(false));
        IniEdit.BackupOnce(file);
        File.Move(tmp, file, true);
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["identity"] = "MyServer",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "identity", Label = "Server name (folder)", FieldType = ConfigFieldType.Text, DefaultValue = "MyServer" },
        ]);
        return fields;
    }
}
