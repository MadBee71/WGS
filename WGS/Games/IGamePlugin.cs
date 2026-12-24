using WGS.Models;

namespace WGS.Games;

public interface IGamePlugin
{
    string GameId { get; }
    string GameName { get; }
    string Description { get; }
    string Category { get; }
    int SteamAppId { get; }
    int SteamClientAppId { get; }  // AppID for steam_appid.txt (0 = same as SteamAppId)
    int GameStoreAppId { get; }    // Game's store AppID for Steam CDN images (may differ from server AppID)
    string Executable { get; }
    /// <summary>The actual binary to launch for this server instance. Defaults to Executable;
    /// override when the binary can differ per server (e.g. Minecraft's custom Java path).</summary>
    string GetExecutable(GameServer server) => Executable;
    string? GetWorkingDirectory(GameServer server);
    int DefaultPort { get; }
    int DefaultQueryPort { get; }
    int DefaultSteamPort { get; }
    int DefaultMaxPlayers { get; }
    bool   RequiresSteamLogin { get; }
    string SteamBranch        { get; }  // beta branch for SteamCMD (empty = default branch)
    string SteamBranchPassword { get; } // password of that beta branch (empty = none)
    bool HasRcon { get; }
    bool HasHeavyInstall { get; }
    bool UseNativeConsole { get; }
    bool UseCtrlCStop { get; }
    int CtrlCStopTimeoutSeconds { get; }
    /// <summary>How long Stop waits for the server to exit after <see cref="GetStopCommand"/> before killing it.
    /// Games that save a world on that command need much longer than the default.</summary>
    int StopCommandTimeoutSeconds => 5;
    /// <summary>When true, steam://connect uses ServerPort instead of QueryPort (e.g. Palworld).</summary>
    bool UseGamePortForConnect { get; }

    // Mod manager support
    bool   SupportsOxide      { get; }   // uMod/Oxide compatible
    string MinecraftFlavor    { get; }   // "paper" | "forge" | "fabric" | "" = none
    bool   SupportsSourceMod  { get; }   // Source engine games that support SourceMod plugins
    /// <summary>The game's own folder inside the server install (srcds "-game" value, e.g. "left4dead2");
    /// SourceMod lives in &lt;install&gt;/&lt;this&gt;/addons/sourcemod. Empty = not known.</summary>
    string SourceModGameDir   { get; }

    // Workshop & config
    int          WorkshopAppId { get; }  // Steam Workshop app ID (0 = no workshop)
    List<string> ConfigFiles   { get; }  // Relative paths to game config files

    /// <summary>Returns true for known harmless log lines that should be hidden from the console.</summary>
    bool IsNoiseLine(string line);
    string BuildStartArguments(GameServer server);
    Dictionary<string, string> GetDefaultSettings();
    List<ConfigField> GetConfigFields();

    /// <summary>For SteamAppId == 0 games that can still be auto-installed from a direct zip download
    /// (e.g. FiveM/RedM's FXServer) — return the current build number and its download URL, or null
    /// if this game truly requires a manual install WGS can't automate.</summary>
    Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server);

    /// <summary>For installs that don't fit the "download one zip and extract it" shape — a single
    /// jar download (Paper, vanilla Minecraft), or running a vendor installer/build step (Forge,
    /// Fabric, Spigot's BuildTools). Checked before <see cref="GetManualDownloadInfoAsync"/>; if this
    /// returns true, the plugin handled the whole install itself and the generic zip flow is skipped.
    /// Returns false for any plugin that doesn't need this (the vast majority).</summary>
    Task<bool> TryCustomInstallAsync(GameServer server, Action<string> log);

    /// <summary>Checks whether a newer build is available than what GameSpecificSettings records as
    /// installed. Returns null if this game doesn't support version checking.</summary>
    Task<string?> CheckForUpdateAsync(GameServer server);

    /// <summary>True if this plugin tracks an installed build number and can check for updates (currently FiveM/RedM).</summary>
    bool SupportsVersionCheck { get; }

    /// <summary>Reads the build number SteamCMD recorded for this install from its app manifest —
    /// works for any Steam-installed game generically. Returns null if SteamAppId is 0 or unreadable.</summary>
    string? GetSteamInstalledBuildId(GameServer server);

    /// <summary>For games with a Recommended/Latest build channel choice (currently FiveM/RedM) —
    /// returns both build numbers so the UI can let the user pick before installing. Both null
    /// if this game doesn't support channel selection.</summary>
    Task<(string? Recommended, string? Latest)> GetAvailableBuildsAsync(GameServer server);
    string? GetStopCommand(GameServer server);

    /// <summary>For RCON-capable games whose stdin doesn't accept a stop command but whose RCON
    /// protocol has its own graceful-shutdown sequence (e.g. Project Zomboid's "quit", or ARK's
    /// "SaveWorld" then "DoExit") — sent in order, one per RCON round-trip, before falling back
    /// to a hard kill. Null (default) means this game has no known RCON stop sequence.</summary>
    string[]? GetRconStopCommand(GameServer server);
    /// <summary>The TCP port WGS connects to for RCON when the server has no explicit RCON port set.</summary>
    int GetRconPort(GameServer server);
    /// <summary>The password WGS uses for RCON. Normally the server's own RconPassword; srcds games read the
    /// rcon_password the server actually runs with from its server.cfg, which wins over the command line.</summary>
    string GetRconPassword(GameServer server);
    Task PreStartAsync(GameServer server);
    Task PostInstallAsync(GameServer server, Action<string> log);
    Task PostUpdateAsync(GameServer server, Action<string> log);

    /// <summary>
    /// Returns an error message if the server's settings would prevent it from starting
    /// correctly (e.g. a password too short for the game's own requirements), or null if
    /// everything checks out. Checked right before launching the process.
    /// </summary>
    string? ValidateBeforeStart(GameServer server);

    /// <summary>Set when the game's dedicated server no longer works (support ended, server files or backend
    /// gone). WGS then refuses to install or start it and shows this text instead.</summary>
    string? SupportEndedNote => null;

    /// <summary>Files in the game's download that belong to the server owner once they exist (paths from the server folder): an update keeps them.</summary>
    IReadOnlyList<string> OwnerFiles => [];

    /// <summary>Called once after a downloaded game has been installed into a folder that did not have it yet.</summary>
    Task OnNewInstallAsync(Models.GameServer server) => Task.CompletedTask;
    Dictionary<string, string> GetProcessEnvironmentVariables(GameServer server);

    // Player management via RCON (optional — return null if not supported)
    string? GetKickCommand(string playerName);
    string? GetKickCommand(string playerName, string reason);
    string? GetBanCommand(string playerName);
    string? GetBanCommand(string playerName, string reason);
    string? GetUnbanCommand(string playerName);
    string? GetPlayersCommand();

    /// <summary>
    /// Returns the console command to broadcast a message to all connected players,
    /// or null if this game has no known way to do that. Used for restart warnings.
    /// </summary>
    string? GetBroadcastCommand(string message);

    /// <summary>
    /// Token that selects the RCON response parser.
    /// Values: "source" | "rust" | "minecraft" | "ark" | "unreal" | "battleye" | ""
    /// </summary>
    string EngineFamily { get; }

    /// <summary>RCON commands that report the tick rate / server FPS, tried in order until one gives a reading
    /// (the first that works is remembered). Empty = no RCON tick rate for this game.</summary>
    IReadOnlyList<string> GetTickRateCommands(GameServer server) => [];

    /// <summary>Reads the reply of one of <see cref="GetTickRateCommands"/>; null if it is not a tick rate reply.</summary>
    TickRate? ParseTickRate(string command, string reply) => null;

    /// <summary>A tick rate the server writes into its own console/log output on its own (7 Days to Die, Arma Reforger);
    /// null for any other line.</summary>
    TickRate? ParseTickRateLogLine(string line) => null;

    /// <summary>True when <see cref="ParseTickRateLogLine"/> can give readings for this game.</summary>
    bool HasLogTickRate => false;
}

public class ConfigField
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public ConfigFieldType FieldType { get; set; } = ConfigFieldType.Text;
    public string DefaultValue { get; set; } = string.Empty;
    public string[]? Options { get; set; }
    /// <summary>Dropdown only: true when the options are the only valid values (a fixed list). False (default) means the
    /// options are suggestions and any other value can be typed, e.g. a custom map or game mode.</summary>
    public bool Strict { get; set; }
    public int Min { get; set; }
    public int Max { get; set; }
}

public enum ConfigFieldType { Text, Number, Password, Toggle, Dropdown, Slider }
