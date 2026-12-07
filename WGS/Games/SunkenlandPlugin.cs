using System.IO;
using WGS.Models;

namespace WGS.Games;

public class SunkenlandPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "sunkenland";
    public override string GameName        => "Sunkenland";
    public override string Description     => "Post-apocalyptic water world survival — runs a world made in the game";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 2667530;
    public override int    GameStoreAppId  => 2080690;
    public override int    WorkshopAppId   => 2667530;

    public string ModTargetDirectory => @"Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => "Sunkenland-DedicatedServer.exe";
    public override int    DefaultPort     => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 8;
    protected override bool FilterUnityShaderNoise => true;

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    // Ctrl+C is the documented way to stop the server.
    public override bool UseCtrlCStop => true;

    /// <summary>Worlds are folders named "&lt;world name&gt;~&lt;GUID&gt;" here; the server cannot make a world itself.</summary>
    public static string WorldsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Vector3 Studio", "Sunkenland", "Worlds");

    /// <summary>The world folder for the server's GUID, or null when there is none.</summary>
    public static string? WorldFolder(GameServer s)
    {
        var guid = (s.GameSpecificSettings.GetValueOrDefault("worldGuid") ?? "").Trim();
        if (guid.Length == 0 || !Directory.Exists(WorldsDir)) return null;
        return Directory.EnumerateDirectories(WorldsDir).FirstOrDefault(d => Path.GetFileName(d).EndsWith("~" + guid, StringComparison.OrdinalIgnoreCase));
    }

    // The options the server knows (-worldGuid, -password, -maxPlayerCapacity, -region). The -name/-maxplayers options
    // passed before do not exist, and without -worldGuid the server has no world to run.
    public override string BuildStartArguments(GameServer s)
    {
        var args = $"-nographics -batchmode -worldGuid {S(s, "worldGuid", "").Trim()} -region {S(s, "region", "eu")} " +
                   $"-maxPlayerCapacity {Math.Clamp(s.MaxPlayers, 3, 15)}";
        if (!string.IsNullOrEmpty(s.ServerPassword)) args += $" -password \"{s.ServerPassword}\"";
        return args;
    }

    public override string? ValidateBeforeStart(GameServer s)
    {
        if (!string.IsNullOrEmpty(s.ServerPassword) && (s.ServerPassword.Length > 8 || s.ServerPassword.Any(c => c > 127 || c == '"')))
            return "Sunkenland's server password can be at most 8 characters (plain letters and numbers).";
        var guid = S(s, "worldGuid", "").Trim();
        if (guid.Length == 0 || WorldFolder(s) == null)
        {
            try { Directory.CreateDirectory(WorldsDir); } catch { }
            return "Sunkenland's server runs a world made in the game: it cannot create one itself. Make a world in the game, " +
                   $"copy its folder (named \"<world name>~<GUID>\") from the game's Worlds folder to {WorldsDir}, " +
                   "and put the GUID (the part after \"~\") in the server's \"World GUID\" setting." +
                   (guid.Length > 0 ? $" No world folder ends with \"~{guid}\" there yet." : "");
        }
        return null;
    }

    // The server asks Steam to start it again through the Steam client when it has no app id of its own. On a PC
    // where Steam is running that shows "Missing license" and the server does not start.
    public override Task PreStartAsync(GameServer s)
    {
        var appIdFile = Path.Combine(s.InstallPath, "steam_appid.txt");
        if (!File.Exists(appIdFile)) File.WriteAllText(appIdFile, SteamAppId.ToString());
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldGuid"] = "",
        ["region"] = "eu",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "worldGuid", Label = "World GUID", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "The part after \"~\" in the world's folder name. The world is made in the game and copied to the server's Worlds folder." },
            new() { Key = "region", Label = "Region", FieldType = ConfigFieldType.Dropdown, DefaultValue = "eu",
                    Options = ["eu", "us", "usw", "asia", "jp", "kr", "sa", "cn"] },
        ]);
        return fields;
    }
}
