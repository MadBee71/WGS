using System.IO;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

public class TModLoaderPlugin : GamePluginBase, IConsoleLogPlugin
{
    public override string GameId          => "tmodloader";
    public override string GameName        => "tModLoader";
    public override string Description     => "Terraria's official mod loader with its own dedicated server";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 0; // free, open source — downloaded directly from GitHub releases
    // start-tModLoaderServer.bat only does `start "" busybox64.exe bash ...` — it opens its own window and exits, so
    // WGS would lose track of the real server and the console. Run the same busybox bash + script directly instead.
    public override IReadOnlyList<string> OwnerFiles => [@"serverconfig.txt"];
    public override string Executable      => @"LaunchUtils\busybox64.exe";
    public override string? GetWorkingDirectory(GameServer server) => server.InstallPath;
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 7777;
    public override int    DefaultMaxPlayers => 8;

    public override Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server)
        => Task.FromResult<(string, string)?>(("latest", "https://github.com/tModLoader/tModLoader/releases/latest/download/tModLoader.zip"));

    // Everything the server saves (worlds, mods, mod settings) goes to <install>\SaveData via -tmlsavedirectory.
    // Without it the server saves to Documents\My Games\Terraria\tModLoader, and because -world then never points to
    // an existing file, -autocreate made a new world (World2, World3, ...) at every start.
    internal static string SaveDir(GameServer s)   => Path.Combine(s.InstallPath, "SaveData");
    internal static string WorldsDir(GameServer s) => Path.Combine(SaveDir(s), "Worlds");
    private  static string LegacyDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Terraria", "tModLoader");

    private string WorldName(GameServer s)
    {
        var name = S(s, "worldName", "World").Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
        return name.Length == 0 ? "World" : name;
    }

    // The server is run with the .NET runtime tModLoader's own start script installs into <install>\dotnet. Running it
    // directly keeps WGS on the real server process (through busybox the server outlived a kill of the script). Only
    // when that runtime is missing (first start, or a tModLoader update that needs another .NET version) does the
    // start go through the script, which installs it.
    private const string DotnetExe = @"dotnet\dotnet.exe";

    private static bool RuntimeReady(GameServer s)
    {
        try
        {
            if (!File.Exists(Path.Combine(s.InstallPath, DotnetExe))) return false;
            var config = File.ReadAllText(Path.Combine(s.InstallPath, "tModLoader.runtimeconfig.json"));
            var version = Regex.Match(config, "\"version\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
            return version.Length > 0 && Directory.Exists(Path.Combine(s.InstallPath, "dotnet", "shared", "Microsoft.NETCore.App", version));
        }
        catch { return false; }
    }

    public override string GetExecutable(GameServer server) => RuntimeReady(server) ? DotnetExe : Executable;

    public override Dictionary<string, string> GetProcessEnvironmentVariables(GameServer server)
        => new() { ["DOTNET_ROLL_FORWARD"] = "Disable" };

    public override string BuildStartArguments(GameServer s)
    {
        var world = WorldName(s);
        var pass  = string.IsNullOrWhiteSpace(s.ServerPassword) ? "" : $" -password \"{s.ServerPassword}\"";
        // busybox bash eats backslashes, so paths must use forward slashes (the server accepts them too).
        var worldPath = Path.Combine(WorldsDir(s), world + ".wld").Replace('\\', '/');
        var saveDir   = SaveDir(s).Replace('\\', '/');
        var serverArgs = $"-port {s.ServerPort} -players {s.MaxPlayers}" +
                         $" -tmlsavedirectory \"{saveDir}\" -world \"{worldPath}\"" +
                         $" -worldname \"{world}\" -autocreate 2 -secure{pass}";
        // -nosteam: the script would otherwise wait for an answer to "Use steam server (y/n)".
        return RuntimeReady(s)
            ? $"tModLoader.dll -server -config serverconfig.txt {serverArgs}"
            : $"bash ./start-tModLoaderServer.sh -nosteam {serverArgs}";
    }

    // The server only reads commands from a real console (with redirected input it never sees them, so "exit" did
    // not stop it and the world was not saved). It runs in a hidden console of its own, its commands are typed into
    // that console, and the console tab shows its log file.
    public bool OwnHiddenConsole     => true;
    public bool AcceptsTypedCommands => true;
    public (string Folder, string Pattern) GetConsoleLog(GameServer server) => (Path.Combine(server.InstallPath, "tModLoader-Logs"), "server.log");
    public bool IsRunLog(FileInfo file, DateTime startedUtc) => file.LastWriteTimeUtc >= startedUtc.AddSeconds(-2);
    public string? FormatLogLine(string line)
    {
        // "[12:44:36.173] [Main Thread/INFO] [StatusText]: Server started" -> "Server started"; stack traces of the
        // exceptions tModLoader logs as "Silently Caught" are left out.
        if (line.StartsWith("   at ") || line.Length == 0) return null;
        var m = Regex.Match(line, @"^\[[\d:.]+\] \[[^\]]*\] \[[^\]]*\]: (.*)$");
        if (!m.Success) return Regex.IsMatch(line, @"^System\.[\w.]*Exception: ") ? null : line;
        return m.Groups[1].Value.StartsWith("Silently Caught Exception") ? null : m.Groups[1].Value;
    }

    // A server that ran before this fix has its world and mods in Documents\My Games\Terraria\tModLoader. Copy them
    // (never move: other servers or the game may use them) the first time the new save folder is used: the newest
    // "<world name>.wld" / "<world name><n>.wld" becomes this server's world.
    public override Task PreStartAsync(GameServer s)
    {
        var world = WorldName(s);
        var target = Path.Combine(WorldsDir(s), world + ".wld");
        if (!Directory.Exists(SaveDir(s)) && Directory.Exists(LegacyDir))
        {
            try
            {
                var legacyWorlds = Path.Combine(LegacyDir, "Worlds");
                var pattern = new Regex("^" + Regex.Escape(world) + @"\d*\.wld$", RegexOptions.IgnoreCase);
                var newest = Directory.Exists(legacyWorlds)
                    ? new DirectoryInfo(legacyWorlds).GetFiles("*.wld").Where(f => pattern.IsMatch(f.Name)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
                    : null;
                Directory.CreateDirectory(WorldsDir(s));
                if (newest != null)
                {
                    File.Copy(newest.FullName, target);
                    var twld = Path.ChangeExtension(newest.FullName, ".twld");
                    if (File.Exists(twld)) File.Copy(twld, Path.ChangeExtension(target, ".twld"));
                }
                foreach (var sub in new[] { "Mods", "ModConfigs" })
                {
                    var from = Path.Combine(LegacyDir, sub);
                    if (Directory.Exists(from)) CopyDirectory(from, Path.Combine(SaveDir(s), sub));
                }
            }
            catch { /* a failed copy must not stop the server from starting; the old files stay where they were */ }
        }
        Directory.CreateDirectory(WorldsDir(s));
        return Task.CompletedTask;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: false);
        foreach (var dir in Directory.GetDirectories(from)) CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    public override string? GetStopCommand(GameServer server) => "exit";
    public override int StopCommandTimeoutSeconds => 90; // saves the world first

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldName"] = "World",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "worldName", Label = "World name", FieldType = ConfigFieldType.Text, DefaultValue = "World",
                    Description = "The world in SaveData\\Worlds that the server runs; it is created on the first start if it does not exist yet." },
        ]);
        return fields;
    }
}
