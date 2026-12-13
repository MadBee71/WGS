using System.IO;
using WGS.Models;

namespace WGS.Games;

public abstract class GamePluginBase : IGamePlugin
{
    public abstract string GameId { get; }
    public abstract string GameName { get; }
    public abstract string Description { get; }
    public abstract string Category { get; }
    public abstract int SteamAppId { get; }
    public abstract string Executable { get; }
    public abstract int DefaultPort { get; }
    public abstract int DefaultQueryPort { get; }
    public virtual  int DefaultSteamPort { get; } = 0;
    public abstract int DefaultMaxPlayers { get; }
    public virtual bool   RequiresSteamLogin => false;
    public virtual string SteamBranch        => string.Empty;
    public virtual string SteamBranchPassword => string.Empty;
    public virtual bool   HasRcon            => false;
    /// <summary>True when the install compiles locally (e.g. Spigot/BuildTools) and can lag the machine.</summary>
    public virtual bool   HasHeavyInstall    => false;
    public virtual bool   UseNativeConsole        => false;
    /// <summary>True for games with no stop command that save and exit on Ctrl+C. Stop then sends it
    /// (see ConsoleCtrlHelper) and only falls back to the hard kill if the game doesn't exit in time.</summary>
    public virtual bool   UseCtrlCStop            => false;
    /// <summary>How long Stop waits for the game to exit after Ctrl+C before it is killed.</summary>
    public virtual int    CtrlCStopTimeoutSeconds => 90;
    public virtual int    StopCommandTimeoutSeconds => 5;
    public virtual bool   UseGamePortForConnect   => false;
    public virtual bool   SupportsOxide      => false;
    public virtual string MinecraftFlavor    => string.Empty;
    public virtual bool   SupportsSourceMod  => false;
    public virtual string SourceModGameDir   => string.Empty;
    public virtual int    WorkshopAppId      => 0;
    public virtual List<string> ConfigFiles  => [];
    public virtual int SteamClientAppId => 0;
    public virtual int GameStoreAppId   => 0; // override in each plugin with the game's store AppID

    public virtual string GetExecutable(GameServer server) => Executable;

    // Override to force a specific working directory when the exe lives in a sub-folder
    // but the server expects to run from the install root (e.g. Project Zomboid jre64\bin\java.exe).
    public virtual string? GetWorkingDirectory(GameServer server) => null;

    /// <summary>For SteamAppId == 0 games that can still be auto-installed from a direct zip download
    /// (e.g. FiveM/RedM's FXServer) — return the current build number and its download URL, or null
    /// if this game truly requires a manual install WGS can't automate.</summary>
    public virtual Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server) => Task.FromResult<(string, string)?>(null);

    /// <summary>For installs that don't fit the "download one zip and extract it" shape — a single
    /// jar download (Paper, vanilla Minecraft), or running a vendor installer/build step (Forge,
    /// Fabric, Spigot's BuildTools). Returns false for any plugin that doesn't need this.</summary>
    public virtual Task<bool> TryCustomInstallAsync(GameServer server, Action<string> log) => Task.FromResult(false);

    /// <summary>Checks whether a newer build is available than what GameSpecificSettings records as
    /// installed. Returns null if this game doesn't support version checking.</summary>
    public virtual Task<string?> CheckForUpdateAsync(GameServer server) => Task.FromResult<string?>(null);

    /// <summary>True if this plugin tracks an installed build number and can check for updates (currently FiveM/RedM).</summary>
    public virtual bool SupportsVersionCheck => false;

    /// <summary>For games with a Recommended/Latest build channel choice (currently FiveM/RedM) —
    /// returns both build numbers so the UI can let the user pick before installing.</summary>
    public virtual Task<(string? Recommended, string? Latest)> GetAvailableBuildsAsync(GameServer server)
        => Task.FromResult<(string?, string?)>((null, null));

    /// <summary>
    /// Reads the build number SteamCMD itself recorded for this install, straight from the app
    /// manifest it always writes (steamapps/appmanifest_&lt;id&gt;.acf, "buildid" field) — works for
    /// every Steam-installed game generically, no per-plugin tracking needed.
    /// </summary>
    public string? GetSteamInstalledBuildId(GameServer server)
    {
        if (SteamAppId <= 0) return null;
        try
        {
            var path = Path.Combine(server.InstallPath, "steamapps", $"appmanifest_{SteamAppId}.acf");
            if (!File.Exists(path)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(
                File.ReadAllText(path), "\"buildid\"\\s*\"(\\d+)\"");
            return match.Success ? match.Groups[1].Value : null;
        }
        catch { return null; }
    }

    /// <summary>Set true in Unity-based game plugins to suppress harmless shader/GPU noise lines.</summary>
    protected virtual bool FilterUnityShaderNoise => false;

    public virtual bool IsNoiseLine(string line)
    {
        if (!FilterUnityShaderNoise) return false;
        return line.Contains("shader is not supported on this GPU") ||
               line.Contains("Shader Unsupported:") ||
               line.Contains("Shader Did you use #pragma only_renderers") ||
               line.Contains("Shader If subshaders removal was intentional") ||
               line.Contains("3D Noise requires higher shader capabilities") ||
               line.Contains("Microsoft Media Foundation video decoding") ||
               line.StartsWith("WARNING: Shader ");
    }
    public abstract string BuildStartArguments(GameServer server);
    public abstract Dictionary<string, string> GetDefaultSettings();
    public abstract List<ConfigField> GetConfigFields();
    public virtual string? GetStopCommand(GameServer server) => null;

    /// <summary>For RCON-capable games whose stdin doesn't accept a stop command but whose RCON
    /// protocol has its own graceful-shutdown sequence (e.g. Project Zomboid's "quit", or ARK's
    /// "SaveWorld" then "DoExit") — sent in order, one per RCON round-trip, before falling back
    /// to a hard kill. Null (default) means this game has no known RCON stop sequence.</summary>
    public virtual string[]? GetRconStopCommand(GameServer server) => null;

    /// <summary>The " -ip &lt;address&gt;" argument for srcds games. srcds only listens on one adapter's address when no -ip is given
    /// (verified: it bound the LAN address and ignored loopback), so WGS's own RCON/A2S connections to 127.0.0.1 never reached it —
    /// and on a machine with several adapters it can pick the wrong one. 0.0.0.0 (the default) = listen on all addresses.</summary>
    protected static string SrcdsIpArg(GameServer s)
        => " -ip " + (string.IsNullOrWhiteSpace(s.ServerIp) ? "0.0.0.0" : s.ServerIp.Trim());

    /// <summary>" +rcon_password" argument for srcds games. WGS stops srcds over RCON ("quit"), so the server's RCON password must
    /// equal the one WGS holds — a shipped default server.cfg doesn't set it, and the cfg is never overwritten once it exists.
    /// Only passed when the password is a plain token (it ends up on the command line); otherwise the generated server.cfg is the fallback.</summary>
    protected static string SrcdsRconArg(GameServer s)
        => System.Text.RegularExpressions.Regex.IsMatch(s.RconPassword ?? "", @"^[A-Za-z0-9_\-]+$") ? $" +rcon_password \"{s.RconPassword}\"" : "";

    /// <summary>Creates &lt;install&gt;\&lt;gameDir&gt;\cfg\server.cfg with name/password/RCON password if it doesn't exist yet.</summary>
    protected static void WriteSrcdsServerCfg(GameServer s, string gameDir)
        => WriteConfigIfMissing(Path.Combine(s.InstallPath, gameDir, "cfg", "server.cfg"),
            $"hostname \"{s.ServerName}\"{Environment.NewLine}sv_password \"{s.ServerPassword}\"{Environment.NewLine}rcon_password \"{s.RconPassword}\"{Environment.NewLine}");

    /// <summary>RCON port used when none is set explicitly. The long-standing default is game port + 10
    /// (kept for every game that doesn't override this); srcds games serve RCON on the game port itself.</summary>
    public virtual int GetRconPort(GameServer server) => server.RconPort > 0 ? server.RconPort : server.ServerPort + 10;

    /// <summary>srcds executes server.cfg after the command line, so a cfg that already sets rcon_password (shipped or
    /// edited by the user) overrides whatever WGS passes — and a wrong password makes srcds ban 127.0.0.1 for the rest of
    /// the run. WGS therefore uses the password found in the game's server.cfg, and its own only when the cfg has none.</summary>
    public virtual string GetRconPassword(GameServer server)
    {
        if (EngineFamily == SourceRcon.Family && SourceModGameDir.Length > 0)
        {
            try
            {
                var cfg = Path.Combine(server.InstallPath, SourceModGameDir, "cfg", "server.cfg");
                if (File.Exists(cfg))
                {
                    var matches = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(cfg),
                        "^[ \t]*rcon_password[ \t]+\"?([^\"\r\n/]+?)\"?[ \t]*(//.*)?\r?$",
                        System.Text.RegularExpressions.RegexOptions.Multiline);
                    if (matches.Count > 0 && matches[^1].Groups[1].Value.Trim().Length > 0)
                        return matches[^1].Groups[1].Value.Trim();
                }
            }
            catch { /* unreadable cfg — fall back to WGS's own password */ }
        }
        return server.RconPassword;
    }
    public virtual Task PreStartAsync(GameServer server) => Task.CompletedTask;

    /// <summary>Called after a successful SteamCMD install or update. Override to apply post-install
    /// steps such as overlaying a mod on top of the base game files.</summary>
    public virtual Task PostInstallAsync(GameServer server, Action<string> log) => Task.CompletedTask;
    public virtual Task PostUpdateAsync(GameServer server, Action<string> log) => Task.CompletedTask;
    public virtual string? ValidateBeforeStart(GameServer server) => null;
    public virtual string? SupportEndedNote => null;
    public virtual IReadOnlyList<string> OwnerFiles => [];
    public virtual Task OnNewInstallAsync(GameServer server) => Task.CompletedTask;
    public virtual Dictionary<string, string> GetProcessEnvironmentVariables(GameServer server) => [];

    // Player management — override in plugins that support RCON player commands
    public virtual string? GetKickCommand(string playerName)                => null;
    public virtual string? GetKickCommand(string playerName, string reason) => GetKickCommand(playerName);
    public virtual string? GetBanCommand(string playerName)                 => null;
    public virtual string? GetBanCommand(string playerName, string reason)  => GetBanCommand(playerName);
    public virtual string? GetUnbanCommand(string playerName)               => null;
    public virtual string? GetPlayersCommand()                              => null;
    public virtual string  EngineFamily                                     => string.Empty;

    public virtual string? GetBroadcastCommand(string message) => EngineFamily switch
    {
        SourceRcon.Family    => SourceRcon.Broadcast(message),
        RustRcon.Family      => RustRcon.Broadcast(message),
        MinecraftRcon.Family => MinecraftRcon.Broadcast(message),
        ArkRcon.Family       => ArkRcon.Broadcast(message),
        _                    => null, // no known broadcast syntax for this engine family
    };

    // Tick rate over RCON, by engine family. Formats: see TickRateParsers. CS2 and Insurgency: Sandstorm use the Source
    // RCON family but have no "stats" reply in the classic layout, so they turn it off.
    public virtual IReadOnlyList<string> GetTickRateCommands(GameServer server) => EngineFamily switch
    {
        SourceRcon.Family    => ["stats"],
        RustRcon.Family      => ["serverinfo"],
        MinecraftRcon.Family => ["tick query", "tps"],   // vanilla 1.20.3+ (also Paper/Spigot); older Paper/Spigot: tps
        _                    => [],
    };

    public virtual TickRate? ParseTickRateLogLine(string line) => null;
    public virtual bool HasLogTickRate => false;

    public virtual TickRate? ParseTickRate(string command, string reply) => command switch
    {
        "stats"      => TickRateParsers.SourceStats(reply),
        "serverinfo" => TickRateParsers.RustServerInfo(reply),
        "tick query" => TickRateParsers.MinecraftTickQuery(reply),
        "tps"        => TickRateParsers.MinecraftTps(reply),
        _            => null,
    };

    public override string ToString() => $"{GameName}  ({Category})";

    /// <summary>Writes content to path only if the file does not yet exist.</summary>
    protected static void WriteConfigIfMissing(string path, string content)
    {
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// A settings file that WGS creates itself: the values set in WGS are written into it at every start, the rest of the
    /// file stays. A file that was there before (shipped with the game, or written by the owner) is never changed.
    /// </summary>
    /// <summary>
    /// Lets WGS keep its settings current in a file that came with the game or that the server writes itself.
    /// Called for a new installation only, so the files of existing servers stay as they are.
    /// </summary>
    protected static void MarkManaged(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".wgs-managed", "WGS keeps its own settings current in the file next to this one. Delete this marker to manage the file yourself.");
    }

    protected static void WriteManagedConfig(string path, string seed, Func<string, string> apply)
    {
        var marker = path + ".wgs-managed";
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, apply(seed));
            MarkManaged(path);
            return;
        }
        if (!File.Exists(marker)) return;
        var old = File.ReadAllText(path);
        var updated = apply(old);
        if (updated != old) File.WriteAllText(path, updated);
    }

    protected string S(GameServer server, string key, string fallback = "")
        => server.GameSpecificSettings.TryGetValue(key, out var v) ? v : fallback;

    protected List<ConfigField> BaseFields()
    {
        var fields = new List<ConfigField>
        {
            new() { Key = "serverName", Label = "Server name",  FieldType = ConfigFieldType.Text,     DefaultValue = GameName + " Server" },
            new() { Key = "maxPlayers", Label = "Max players",  FieldType = ConfigFieldType.Number,   DefaultValue = DefaultMaxPlayers.ToString(), Min = 1, Max = 256 },
            new() { Key = "serverPass", Label = "Password",     FieldType = ConfigFieldType.Password, DefaultValue = "" },
        };
        if (SteamAppId > 0)
            fields.Add(new() { Key = "steamBranch", Label = "Beta branch", FieldType = ConfigFieldType.Text, DefaultValue = SteamBranch,
                               Description = "SteamCMD beta branch to use (e.g. \"public\", \"experimental\"). Leave empty for the default release branch." });
        return fields;
    }
}
