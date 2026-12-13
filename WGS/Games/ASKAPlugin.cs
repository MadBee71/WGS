using System.IO;
using WGS.Models;

namespace WGS.Games;

public class ASKAPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "aska";
    public override string GameName        => "ASKA";
    public override string Description     => "Viking village survival co-op — needs a Steam game server token unless Steam runs on the PC";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 3246670;
    public override int    GameStoreAppId  => 1898300;
    public override int    WorkshopAppId   => 3246670;

    public string ModTargetDirectory => @"Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => "AskaServer.exe";
    public override int    DefaultPort     => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 4;
    protected override bool FilterUnityShaderNoise => true;

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    /// <summary>The server keeps its saves here ("server" folder next to the game's own save folders).</summary>
    public static string SaveDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Sand Sailor Studio", "Aska", "data", "server");

    private static string PropertiesPath(GameServer s) => Path.Combine(s.InstallPath, "server properties.txt");

    // The server takes its settings only from "server properties.txt" (-propertiesPath, as its own AskaServer.bat
    // does): the -port/-name/-password/-maxplayers options passed before were not read, so the port, name and
    // password set in WGS never reached the game.
    public override string BuildStartArguments(GameServer s) => $"-propertiesPath \"{PropertiesPath(s)}\"";

    // AskaServer.bat sets this; the server uses the game's app id for Steam. The same id is also written to
    // steam_appid.txt next to the server: a fresh install failed Steam startup without it (GitHub issue #20).
    public override int    SteamClientAppId => 1898300;
    public override Dictionary<string, string> GetProcessEnvironmentVariables(GameServer server) => new() { ["SteamAppId"] = "1898300" };

    public override Task PreStartAsync(GameServer s)
    {
        var path = PropertiesPath(s);
        if (!File.Exists(path)) return Task.CompletedTask;
        var lines = File.ReadAllLines(path);
        Set(lines, "server name", s.ServerName);
        // Only a name typed into WGS replaces the file's (GitHub issue #21: the field's old default "ASKAWorld" was
        // written at every start and undid the owner's own display name). "ASKAWorld" still fills an empty line.
        var session = S(s, "worldName").Trim();
        if (session.Length > 0 && session != "ASKAWorld") Set(lines, "display name", session);
        else if (lines.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\s*display name\s*=\s*$"))) Set(lines, "display name", "ASKAWorld");
        Set(lines, "password", s.ServerPassword ?? "");
        Set(lines, "steam game port", s.ServerPort.ToString());
        Set(lines, "steam query port", (s.QueryPort > 0 ? s.QueryPort : DefaultQueryPort).ToString());
        var token = S(s, "authToken", "");
        if (token.Length > 0) Set(lines, "authentication token", token);
        File.WriteAllLines(path, lines);
        return Task.CompletedTask;
    }

    // "key = value" lines; comments start with "//". Line breaks and "=" would break the file, so they are left out.
    private static void Set(string[] lines, string key, string value)
    {
        value = value.Replace("\r", "").Replace("\n", "").Replace("=", "");
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("//")) continue;
            var eq = line.IndexOf('=');
            if (eq > 0 && line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{key} = {value}";
                return;
            }
        }
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldName"] = "",
        ["authToken"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields().Where(f => f.Key != "maxPlayers").ToList();
        fields.AddRange([
            new() { Key = "worldName", Label = "Session name", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "The 'display name' in server properties.txt. Empty = the name in the file is kept." },
            new() { Key = "authToken", Label = "Game server token", FieldType = ConfigFieldType.Password, DefaultValue = "",
                    Description = "Needed when Steam is not running and logged in on this PC — without it the session does not open (\"CustomAuthenticationFailed\"). Create one at steamcommunity.com/dev/managegameservers for app 1898300." },
        ]);
        return fields;
    }
}
