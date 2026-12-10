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

    public override Task PreStartAsync(GameServer s)
    {
        if (string.IsNullOrEmpty(s.ServerPassword)) return Task.CompletedTask;   // keep whatever the file has
        var file = HostSettingsFile(s);
        var seed = Path.Combine(s.InstallPath, "VRisingServer_Data", "StreamingAssets", "Settings", "ServerHostSettings.json");
        var src = File.Exists(file) ? file : seed;
        if (!File.Exists(src)) return Task.CompletedTask;
        Newtonsoft.Json.Linq.JObject json;
        try { json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(src)); }
        catch { return Task.CompletedTask; }                                    // unreadable: leave it alone
        json["Password"] = s.ServerPassword;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".wgs-tmp";
        File.WriteAllText(tmp, json.ToString(Newtonsoft.Json.Formatting.Indented), new System.Text.UTF8Encoding(false));
        IniEdit.BackupOnce(file);
        File.Move(tmp, file, true);
        return Task.CompletedTask;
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
        return fields;
    }
}
