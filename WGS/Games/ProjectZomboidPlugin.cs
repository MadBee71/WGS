using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using WGS.Models;

namespace WGS.Games;

public class ProjectZomboidPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin, ISelfUpdatingModsPlugin
{
    public override string GameId          => "projectzomboid";
    public override string GameName        => "Project Zomboid";
    public override string Description     => "Hardcore zombie survival RPG with deep simulation";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 380870;
    public override int    GameStoreAppId  => 108600;
    public override int    WorkshopAppId   => 108600;

    public string ModTargetDirectory => "mods";
    // The mod ids (mod.info) are noted when the item is downloaded: the item sits in WGS's own SteamCMD folder, which the
    // server's start does not know about. The link in "mods" is kept as before; it needs a privilege some PCs do not
    // grant, and nothing depends on it, so a failure there must not show up as a failed install.
    public async Task OnModDownloadedAsync(string s, string w, ulong id, string n)
    {
        try
        {
            var ids = ReadModIds(w);
            var dir = Path.Combine(s, ModIdNotesDirectory);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, id + ".txt"), string.Join(Environment.NewLine, ids));
        }
        catch { }
        try { await GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory); } catch { }
    }
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)
    {
        try { File.Delete(Path.Combine(s, ModIdNotesDirectory, id + ".txt")); } catch { }
        return GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    }
    private const string ModIdNotesDirectory = "wgs_mod_ids";
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;

    // Project Zomboid has no standalone exe — launched via its bundled JRE.
    // Working directory must be InstallPath (not jre64\bin\) so Windows finds SDL3.dll and other natives.
    public override string Executable      => @"jre64\bin\java.exe";
    public override string? GetWorkingDirectory(GameServer server) => server.InstallPath;
    public override int    DefaultPort     => 16261;
    public override int    DefaultQueryPort => 16262;
    public override int    DefaultMaxPlayers => 32;
    public override bool   HasRcon         => true;

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    // Zomboid's stdin doesn't accept a stop command, so without this Stop always fell straight
    // through to a hard kill and any progress since the last autosave was lost (reported by
    // DatBrokeBoi, Discord forum "Project Zomboid stop button acting like Kill", 16.9.2026).
    // RCON's "quit" performs a save-and-shutdown — confirmed via the community RCON command
    // reference, not just assumed. StopAsync sends this and gives the process a few seconds to
    // exit on its own before falling back to the kill it always did.
    public override string[]? GetRconStopCommand(GameServer server) => ["quit"];

    // A new server stops at "Enter new administrator password:" and waits on the console for good (or, when
    // nothing answers, crashes creating the admin account). WGS now gives the admin password on the command
    // line while the "admin" account doesn't exist yet: the RCON password, made automatically when empty
    // (and saved, so the user can see it in the server's settings). RCON gets switched on in the server's
    // ini with the same password while it is still off there, so Stop can save and shut the server down.
    public override Task PreStartAsync(GameServer server)
    {
        var ownAdminArg = Regex.IsMatch(server.CustomArgs ?? "", @"(^|\s)-adminpassword(\s|$)", RegexOptions.IgnoreCase);
        if (string.IsNullOrWhiteSpace(server.RconPassword) && (!ownAdminArg && !AdminExists(server) || RconOffInIni(server)))
            server.RconPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        EnableRconInIni(server);
        try { SyncWorkshopModsToIni(server); } catch { /* the server still starts; mods just stay as they were */ }
        return Task.CompletedTask;
    }

    // The Workshop tab only downloads the mods. Project Zomboid loads (and downloads, for players) only what the
    // server's ini lists: WorkshopItems= takes Workshop ids, Mods= takes the mod ids written in each mod's
    // mod.info (not the same thing; one Workshop item can hold several mods). WGS writes both lines from the
    // enabled mods on every start. Entries someone typed in by hand stay; only what WGS wrote earlier and what
    // is no longer enabled is taken out again.
    private const string ManagedItemsKey = "__wgsPzWorkshopItems";
    private const string ManagedModsKey  = "__wgsPzMods";

    private void SyncWorkshopModsToIni(GameServer s)
    {
        if (!s.GameSpecificSettings.TryGetValue("__wgsWorkshopMods", out var raw)) return;
        var items = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.TrimStart('@')).Where(p => ulong.TryParse(p, out _)).Distinct().ToList();

        var oldItems = SplitList(s.GameSpecificSettings.GetValueOrDefault(ManagedItemsKey));
        var oldMods  = SplitList(s.GameSpecificSettings.GetValueOrDefault(ManagedModsKey));
        if (items.Count == 0 && oldItems.Count == 0 && oldMods.Count == 0) return;

        var mods = new List<string>();
        foreach (var item in items)
            foreach (var id in FindModIds(s, item))
                if (!mods.Contains(id, StringComparer.OrdinalIgnoreCase)) mods.Add(id);

        var ini = IniPath(s);
        string text; Encoding enc; string nl;
        if (File.Exists(ini)) text = IniFile.Read(ini, out enc, out nl);
        else
        {
            // First start: the server makes its ini with every default, and keeps what is already in a file.
            if (items.Count == 0) return;
            Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
            text = ""; enc = new UTF8Encoding(false); nl = "\r\n";
        }
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        MergeLine(lines, "WorkshopItems", items, oldItems);
        MergeLine(lines, "Mods", mods, oldMods);

        IniFile.Write(ini, string.Join(nl, lines) + nl, enc);
        s.GameSpecificSettings[ManagedItemsKey] = string.Join(";", items);
        s.GameSpecificSettings[ManagedModsKey]  = string.Join(";", mods);
    }

    /// <summary>Reads and writes the ini in the encoding it already has (UTF-8, or Latin-1 when the bytes are not valid
    /// UTF-8), so text someone wrote in it (comments with non-English letters) is not turned into garbage.</summary>
    private static class IniFile
    {
        public static string Read(string path, out Encoding enc, out string nl)
        {
            var bytes = File.ReadAllBytes(path);
            var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            try { enc = new UTF8Encoding(bom, true); var t = enc.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)); nl = t.Contains("\r\n") ? "\r\n" : "\n"; return t; }
            catch (DecoderFallbackException) { enc = Encoding.Latin1; var t = enc.GetString(bytes); nl = t.Contains("\r\n") ? "\r\n" : "\n"; return t; }
        }

        public static void Write(string path, string text, Encoding enc)
        {
            IniEdit.BackupOnce(path);
            var tmp = path + ".wgs-tmp";
            var body = enc.GetBytes(text);
            var pre = enc.GetPreamble();
            var all = new byte[pre.Length + body.Length];
            pre.CopyTo(all, 0); body.CopyTo(all, pre.Length);
            File.WriteAllBytes(tmp, all);
            File.Move(tmp, path, true);
        }
    }

    private static List<string> SplitList(string? v) =>
        (v ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static void MergeLine(List<string> lines, string key, List<string> wanted, List<string> previouslyManaged)
    {
        var idx = lines.FindLastIndex(l => l.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
        var current = idx >= 0 ? SplitList(lines[idx][(key.Length + 1)..]) : [];
        var merged = current.Where(c => !previouslyManaged.Contains(c, StringComparer.OrdinalIgnoreCase)
                                     && !wanted.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        merged.AddRange(wanted);
        var line = key + "=" + string.Join(";", merged);
        if (idx >= 0) lines[idx] = line; else lines.Add(line);
    }

    /// <summary>The mod ids (from mod.info) inside one Workshop item. B41 keeps them in mods\Name\mod.info,
    /// B42 also in version folders; the same id repeats there.</summary>
    internal static List<string> FindModIds(GameServer s, string workshopItemId)
    {
        // 1. noted at download, 2. the server's own copy of the item (it downloads WorkshopItems itself)
        try
        {
            var note = Path.Combine(s.InstallPath, ModIdNotesDirectory, workshopItemId + ".txt");
            if (File.Exists(note))
            {
                var noted = File.ReadAllLines(note).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                if (noted.Count > 0) return noted;
            }
        }
        catch { }
        var own = ReadModIds(Path.Combine(s.InstallPath, "steamapps", "workshop", "content", "108600", workshopItemId));
        return own.Count > 0 ? own : ReadModIds(Path.Combine(s.InstallPath, "mods", workshopItemId));
    }

    /// <summary>The ids from every mod.info below a Workshop item's folder.</summary>
    internal static List<string> ReadModIds(string itemDir)
    {
        var result = new List<string>();
        if (!Directory.Exists(itemDir)) return result;
        IEnumerable<string> files;
        try { files = Directory.GetFiles(itemDir, "mod.info", SearchOption.AllDirectories); } catch { return result; }
        foreach (var f in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string? id = null;
            try
            {
                foreach (var l in File.ReadLines(f))
                {
                    var m = Regex.Match(l.TrimStart('\uFEFF'), @"^\s*id\s*=\s*(?<v>.+?)\s*$", RegexOptions.IgnoreCase);
                    if (m.Success) { id = m.Groups["v"].Value; break; }
                }
            }
            catch { }
            if (!string.IsNullOrEmpty(id) && !result.Contains(id, StringComparer.OrdinalIgnoreCase)) result.Add(id);
        }
        return result;
    }

    private string IniPath(GameServer s) => Path.Combine(GetDataDirectory(s), "Server", ProfileName(s) + ".ini");

    private bool RconOffInIni(GameServer s)
    {
        try
        {
            var ini = IniPath(s);
            return File.Exists(ini) && File.ReadLines(ini).Any(l => l.Trim().Equals("RCONPassword=", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private void EnableRconInIni(GameServer s)
    {
        if (string.IsNullOrWhiteSpace(s.RconPassword) || !RconOffInIni(s)) return;
        try
        {
            var ini = IniPath(s);
            var lines = File.ReadAllLines(ini);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim().Equals("RCONPassword=", StringComparison.OrdinalIgnoreCase)) lines[i] = "RCONPassword=" + s.RconPassword;
                else if (lines[i].StartsWith("RCONPort=", StringComparison.OrdinalIgnoreCase)) lines[i] = "RCONPort=" + GetRconPort(s);
            }
            File.WriteAllLines(ini, lines);
        }
        catch { }
    }

    /// <summary>True when the server's database already has the "admin" account (or can't be read: then
    /// nothing is passed, as before).</summary>
    private bool AdminExists(GameServer s)
    {
        var db = Path.Combine(GetDataDirectory(s), "db", ProfileName(s) + ".db");
        if (!File.Exists(db)) return false;
        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM whitelist WHERE lower(username) = 'admin'";
            return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }
        catch { return true; }
    }

    // The server downloads the items listed in its profile ini itself, and refreshes outdated ones when it starts.
    public Dictionary<ulong, long> GetInstalledWorkshopMods(GameServer server)
    {
        var result = new Dictionary<ulong, long>();
        var ini = Path.Combine(GetDataDirectory(server), "Server", ProfileName(server) + ".ini");
        var acf = Path.Combine(server.InstallPath, "steamapps", "workshop", $"appworkshop_{WorkshopAppId}.acf");
        if (!File.Exists(ini) || !File.Exists(acf)) return result;

        var line = File.ReadLines(ini).LastOrDefault(l => l.StartsWith("WorkshopItems=", StringComparison.OrdinalIgnoreCase));
        if (line == null) return result;
        var wanted = new HashSet<ulong>();
        foreach (var part in line[(line.IndexOf('=') + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (ulong.TryParse(part, out var id)) wanted.Add(id);

        // Only the "installed" block: the details block further down also holds times of versions not downloaded yet.
        var block = Regex.Match(File.ReadAllText(acf), "\"WorkshopItemsInstalled\"\\s*\\{(?<items>(\\s*\"\\d+\"\\s*\\{[^{}]*\\})*)");
        foreach (Match item in Regex.Matches(block.Groups["items"].Value, "\"(?<id>\\d+)\"\\s*\\{(?<body>[^{}]*)\\}"))
        {
            var time = Regex.Match(item.Groups["body"].Value, "\"timeupdated\"\\s*\"(?<t>\\d+)\"");
            if (time.Success && ulong.TryParse(item.Groups["id"].Value, out var id) && wanted.Contains(id))
                result[id] = long.Parse(time.Groups["t"].Value);
        }
        return result;
    }

    /// <summary>What a backup of this server holds from its data folder: its world, player accounts and settings.
    /// Only this profile's own files: the folder can also hold other servers and the games of someone who plays on this PC.</summary>
    public IEnumerable<string> GetBackupPaths(GameServer s)
    {
        var profile = BackupProfileName(s);
        var data = GetDataDirectory(s);
        yield return Path.Combine(data, "Saves", "Multiplayer", profile);
        foreach (var suffix in new[] { ".db", ".db-journal", ".db-wal" })
            yield return Path.Combine(data, "db", profile + suffix);
        foreach (var suffix in new[] { ".ini", "_SandboxVars.lua", "_spawnpoints.lua", "_spawnregions.lua" })
            yield return Path.Combine(data, "Server", profile + suffix);
    }

    /// <summary>The profile name, checked: an empty or path-like one would reach into other worlds.</summary>
    public string BackupProfileName(GameServer s)
    {
        var profile = ProfileName(s).Trim();
        if (profile.Length == 0 || profile.Trim('.').Length == 0 || profile.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException($"\"{profile}\" is not a usable Project Zomboid server profile name — check \"Server profile name\" in the server's settings.");
        return profile;
    }

    // Where the server keeps its settings: -cachedir= from the custom arguments, otherwise %UserProfile%\Zomboid.
    public static string GetDataDirectory(GameServer s)
    {
        var m = Regex.Match(s.CustomArgs ?? "", "\"-cachedir=(?<d>[^\"]*)\"|-cachedir=(\"(?<d>[^\"]*)\"|(?<d>\\S+))");
        return m.Success && m.Groups["d"].Value.Length > 0
            ? Path.GetFullPath(m.Groups["d"].Value, s.InstallPath)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Zomboid");
    }

    private string ProfileName(GameServer s)
    {
        var m = Regex.Match(s.CustomArgs ?? "", "(^|\\s)-servername\\s+(\"(?<n>[^\"]+)\"|(?<n>\\S+))");
        return m.Success ? m.Groups["n"].Value : S(s, "identity", "servertest");
    }

    public override string BuildStartArguments(GameServer s)
    {
        var identity = S(s, "identity", "servertest");
        var userHome = System.IO.Directory.GetParent(s.InstallPath)?.FullName ?? s.InstallPath;

        // Build absolute classpath from install root so working directory doesn't matter
        var javaDir   = System.IO.Path.Combine(s.InstallPath, "java");
        var b41Jars   = new[]
        {
            "istack-commons-runtime.jar", "jassimp.jar", "javacord-2.0.17-shaded.jar",
            "javax.activation-api.jar", "jaxb-api.jar", "jaxb-runtime.jar", "lwjgl.jar",
            "lwjgl-natives-windows.jar", "lwjgl-glfw.jar", "lwjgl-glfw-natives-windows.jar",
            "lwjgl-jemalloc.jar", "lwjgl-jemalloc-natives-windows.jar", "lwjgl-opengl.jar",
            "lwjgl-opengl-natives-windows.jar", "lwjgl_util.jar", "sqlite-jdbc-3.27.2.1.jar",
            "trove-3.0.3.jar", "uncommons-maths-1.2.3.jar", "commons-compress-1.18.jar",
        };
        // Use all jars found in java/ — covers both B41 and B42
        string classpath;
        if (System.IO.Directory.Exists(javaDir))
        {
            var jars = System.IO.Directory.GetFiles(javaDir, "*.jar")
                           .Select(j => $"\"{j}\"");
            classpath = string.Join(";", jars) + $";\"{javaDir}\"";
        }
        else
        {
            classpath = string.Join(";", b41Jars.Select(j => $"\"{System.IO.Path.Combine(javaDir, j)}\""))
                        + $";\"{javaDir}\"";
        }

        var natives = $"{s.InstallPath}\\natives;{s.InstallPath}\\natives\\win64;{s.InstallPath}";
        return
            $"-Djava.awt.headless=true -Dzomboid.steam=1 -Dzomboid.znetlog=1 " +
            $"-XX:+UseZGC -XX:-CreateCoredumpOnCrash -XX:-OmitStackTraceInFastThrow " +
            $"-Xms4g -Xmx8g \"-Djava.library.path={natives}\" " +
            $"-cp {classpath} zombie.network.GameServer " +
            $"-statistic 0 -port {s.ServerPort} -servername {identity}" +
            AdminPasswordArg(s) +
            (string.IsNullOrWhiteSpace(s.CustomArgs) ? "" : $" {s.CustomArgs}");
    }

    private string AdminPasswordArg(GameServer s)
    {
        if (Regex.IsMatch(s.CustomArgs ?? "", @"(^|\s)-adminpassword(\s|$)", RegexOptions.IgnoreCase)) return "";
        if (string.IsNullOrWhiteSpace(s.RconPassword) || s.RconPassword.Contains('"') || AdminExists(s)) return "";
        return $" -adminpassword \"{s.RconPassword}\"";
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["identity"] = "servertest",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "identity", Label = "Server profile name", FieldType = ConfigFieldType.Text, DefaultValue = "servertest" },
        ]);
        return fields;
    }
}
