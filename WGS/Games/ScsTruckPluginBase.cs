using System.IO;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

/// <summary>Shared base for the SCS Software dedicated servers (Euro Truck Simulator 2, American Truck Simulator).
/// Checked against SCS's dedicated server documentation and by running the ATS server.</summary>
public abstract class ScsTruckPluginBase : GamePluginBase, IWorkshopPlugin
{
    /// <summary>Folder name the game uses inside its home directory, e.g. "American Truck Simulator".</summary>
    protected abstract string HomeFolderName { get; }

    public override int    DefaultPort      => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 8;

    // The documented way to stop the server is Ctrl+C.
    public override bool UseCtrlCStop => true;

    public string ModTargetDirectory => "mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n)
        => GroupDHelper.OnModDownloadedAsync(s, w, id, n, Path.Combine(DataDir(s), "server_config.sii"), "Mods");
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)
        => GroupDHelper.OnModRemovedAsync(s, id, Path.Combine(DataDir(s), "server_config.sii"));
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;

    // Without -homedir the server keeps its settings, logs and the server_packages files in
    // Documents\<game name> (outside the install, so backups missed them). New servers use <install>\home.
    // A server set up before, whose packages files are already in Documents, keeps using that folder.
    private static string HomeDir(string installPath) => Path.Combine(installPath, "home");
    private string LegacyDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), HomeFolderName);
    private bool UsesLegacyHome(string installPath) =>
        !Directory.Exists(HomeDir(installPath)) && File.Exists(Path.Combine(LegacyDataDir, "server_packages.sii"));

    /// <summary>Where the server reads server_config.sii and server_packages.sii/.dat.</summary>
    public string DataDir(string installPath) =>
        UsesLegacyHome(installPath) ? LegacyDataDir : Path.Combine(HomeDir(installPath), HomeFolderName);

    // -server takes the packages file and -server_cfg the config file (the config file used to be passed to
    // -server, so the server never found its packages file and stopped at once).
    public override string BuildStartArguments(GameServer s) =>
        (UsesLegacyHome(s.InstallPath) ? "-nosingle" : $"-nosingle -homedir \"{HomeDir(s.InstallPath)}\"") +
        " -server server_packages.sii -server_cfg server_config.sii";

    // The server stops right away ("Server packages file not found") without these two files, and they can only
    // be made in the game itself.
    public override string? ValidateBeforeStart(GameServer server)
    {
        var dir = DataDir(server.InstallPath);
        if (File.Exists(Path.Combine(dir, "server_packages.sii")) && File.Exists(Path.Combine(dir, "server_packages.dat"))) return null;
        try { Directory.CreateDirectory(dir); } catch { }
        return $"{GameName} needs server_packages.sii and server_packages.dat from the game. In the game, turn the console on " +
               "(set uset g_console \"1\" in config.cfg in the game's Documents folder), press ~ and run export_server_packages. " +
               $"Then copy both files from the game's Documents folder to {dir} and start the server again.";
    }

    // The server writes server_config.sii on its first start; WGS keeps the ports, name, password and player
    // limit in it the same as in WGS. Everything else in the file stays as the user set it.
    public override Task PreStartAsync(GameServer s)
    {
        var cfg = Path.Combine(DataDir(s.InstallPath), "server_config.sii");
        if (!File.Exists(cfg)) return Task.CompletedTask;
        var text = File.ReadAllText(cfg);
        text = SetValue(text, "connection_dedicated_port", s.ServerPort.ToString());
        text = SetValue(text, "query_dedicated_port", (s.QueryPort > 0 ? s.QueryPort : DefaultQueryPort).ToString());
        text = SetValue(text, "max_players", s.MaxPlayers.ToString());
        if (!string.IsNullOrWhiteSpace(s.ServerName)) text = SetValue(text, "lobby_name", Quote(s.ServerName));
        text = SetValue(text, "password", Quote(s.ServerPassword ?? ""));
        File.WriteAllText(cfg, text);
        return Task.CompletedTask;
    }

    private static string Quote(string v) => "\"" + v.Replace("\\", "").Replace("\"", "").Replace("\r", "").Replace("\n", "") + "\"";

    private static string SetValue(string text, string key, string value) =>
        Regex.Replace(text, $@"(?m)^(\s*{Regex.Escape(key)}:)[^\r\n]*", m => m.Groups[1].Value + " " + value);

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
