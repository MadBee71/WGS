using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WGS.Models;

namespace WGS.Games;

/// <summary>
/// Romestead dedicated server (Steam app 4763510, needs a Steam account that owns the game). Started with
/// "Server.exe" and no arguments; everything else is in config.json next to it (community wiki "Romestead Dedicated
/// Server Setup Guide"): Port (UDP, default 8050), Password (null = none), MaxPlayers, and the world to load or create
/// (AutoStartWorldName, AutoCreateAndLoadWorld, AutoCreateWorldSize 0/1/2). WGS writes its settings into config.json
/// before every start and leaves every other key as it is. The console command "stop" saves the world and exits.
/// The server has no query port and no remote console.
/// </summary>
public class RomesteadPlugin : GamePluginBase
{
    public override string GameId          => "romestead";
    public override string GameName        => "Romestead";
    public override string Description     => "Action-adventure survival with co-op for up to 8 players";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 4763510;
    public override int    GameStoreAppId  => 1805320;
    public override bool   RequiresSteamLogin => true;
    public override string Executable      => "Server.exe";
    public override int    DefaultPort     => 8050;       // UDP; the only port the server uses
    public override int    DefaultQueryPort => 8050;      // no query port: same as the game port, so no extra rule is made
    public override int    DefaultMaxPlayers => 8;

    // "stop" saves the whole world and then exits (the wiki's console command list). A big world can take a while.
    public override string? GetStopCommand(GameServer server) => "stop";
    public override int StopCommandTimeoutSeconds => 120;

    public static string ConfigFile(GameServer s)      => Path.Combine(s.InstallPath, "config.json");
    public static string SavedWorldsDir(GameServer s)  => Path.Combine(s.InstallPath, "saved_worlds");

    private static readonly Regex WorldNameRx = new(@"^[A-Za-z0-9][A-Za-z0-9 _.-]{0,39}$", RegexOptions.Compiled);

    public override string? ValidateBeforeStart(GameServer s)
    {
        var world = WorldName(s);
        if (!WorldNameRx.IsMatch(world))
            return "Romestead: the world name may use letters, digits, spaces, '_', '-' and '.' only (at most 40 characters).";

        if (File.Exists(Path.Combine(s.InstallPath, "Server.dll")) && !HasOwnRuntime(s) && !HasDotNet8())
            return "Romestead needs the .NET 8 Runtime (not the ASP.NET Core one) and this PC does not have it. Install the \".NET Runtime 8\" " +
                   "(x64) from Microsoft's .NET download page, then start the server again.";
        return null;
    }

    private static string WorldName(GameServer s)
    {
        var w = S0(s, "worldName", "world").Trim();
        return w.Length == 0 ? "world" : w;
    }

    private static string S0(GameServer s, string key, string fallback)
        => s.GameSpecificSettings.TryGetValue(key, out var v) ? v : fallback;

    // A self-contained install brings its own runtime.
    private static bool HasOwnRuntime(GameServer s)
        => File.Exists(Path.Combine(s.InstallPath, "coreclr.dll")) || File.Exists(Path.Combine(s.InstallPath, "hostfxr.dll"));

    private static bool HasDotNet8()
    {
        var roots = new List<string>();
        void Add(string? r) { if (!string.IsNullOrWhiteSpace(r)) roots.Add(r!); }
        Add(Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64");
            Add(key?.GetValue("InstallLocation") as string);
        }
        catch { /* registry not readable - the folders above decide */ }

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
                if (Directory.Exists(shared) && Directory.EnumerateDirectories(shared, "8.*").Any()) return true;
            }
            catch { }
        }
        return false;
    }

    public override string BuildStartArguments(GameServer s) => "";

    public override async Task PreStartAsync(GameServer s)
    {
        var path = ConfigFile(s);
        JObject root = new();
        if (File.Exists(path))
        {
            try { root = JObject.Parse((await File.ReadAllTextAsync(path)).TrimStart('﻿')); }
            catch (JsonException ex)
            {
                // Do not overwrite a file the user may have edited by hand: say what is wrong instead.
                throw new InvalidOperationException("Romestead: config.json is not valid JSON, so WGS did not start the server. " +
                                                    "Fix the file (or delete it so WGS writes a new one). " + ex.Message);
            }
        }

        root["AutoStartWorldName"]       = WorldName(s);
        root["AutoCreateAndLoadWorld"]   = true;
        root["AutoCreateWorldSize"]      = S0(s, "worldSize", "Standard") switch { "Small" => 0, "Large" => 2, _ => 1 };
        var password = s.ServerPassword ?? "";
        root["Password"]                 = password.Length > 0 ? password : JValue.CreateNull();
        if (s.ServerPort is > 0 and < 65536) root["Port"] = s.ServerPort;
        if (s.MaxPlayers > 0) root["MaxPlayers"] = s.MaxPlayers;
        if (root["EnableCheats"] == null) root["EnableCheats"] = false;   // reserved by the game; kept as the game wants it

        Directory.CreateDirectory(s.InstallPath);
        var tmp = path + ".wgs.tmp";
        await File.WriteAllTextAsync(tmp, root.ToString(Formatting.Indented), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldName"] = "world",
        ["worldSize"] = "Standard",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.Add(new()
        {
            Key = "worldName", Label = "World name", FieldType = ConfigFieldType.Text, DefaultValue = "world",
            Description = "The world the server loads, or creates when it does not exist yet. Another name means another world " +
                          "(the old one stays in saved_worlds). Letters, digits, spaces, '_', '-' and '.' only.",
        });
        fields.Add(new()
        {
            Key = "worldSize", Label = "World size (new worlds)", FieldType = ConfigFieldType.Dropdown, DefaultValue = "Standard",
            Options = ["Small", "Standard", "Large"],
            Description = "Used only when a world is created. Large needs 8 GB of RAM to generate. The server's own recommendation: " +
                          "4 GB RAM for up to 4 players, 8 GB for 5 or more players or a large world.",
        });
        return fields;
    }
}
