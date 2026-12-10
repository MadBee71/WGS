using WGS.Models;

namespace WGS.Games;

public class NecessePlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "necesse";
    public override string GameName        => "Necesse";
    public override string Description     => "Top-down medieval survival and settlement building";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1169370;
    public override int    GameStoreAppId  => 1169370;
    public override int    WorkshopAppId   => 1169370;

    public string ModTargetDirectory => @"Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    // Necesse bundles its own JRE; the server is launched via java.exe -jar Server.jar
    public override string Executable      => @"jre\bin\java.exe";
    // Server.jar sits in the install folder, not next to java.exe: started from jre\bin the server stops with "Unable to access jarfile Server.jar".
    public override string? GetWorkingDirectory(GameServer server) => server.InstallPath;
    public override int    DefaultPort     => 14159;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 32;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
    {
        var world = S(s, "worldName", "MyWorld");
        // -password is listed in the server's own -help (checked 10.12.2026); blank means no password.
        var pw = string.IsNullOrEmpty(s.ServerPassword) ? "" : $" -password \"{s.ServerPassword.Replace("\"", "")}\"";
        return $"-jar Server.jar -world \"{world}\" -port {s.ServerPort} -slots {s.MaxPlayers}{pw}";
    }

    public override string? GetStopCommand(GameServer server) => "stop";
    public override int StopCommandTimeoutSeconds => 90; // saves the world first

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldName"] = "MyWorld",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "worldName", Label = "World name", FieldType = ConfigFieldType.Text, DefaultValue = "MyWorld" },
        ]);
        return fields;
    }
}
