using System.IO;
using Newtonsoft.Json;
using WGS.Models;
using WGS.Services;

namespace WGS.Services;

public class ConfigService
{
    static readonly string ExeDir =
        Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)
        ?? AppContext.BaseDirectory;

    /// <summary>WGS's data folder always lives next to its own exe — one rule, no per-user
    /// %AppData% and no separate %ProgramData% case for the service host. This works
    /// identically whether the exe is run interactively or as a background Windows Service
    /// (a service can read/write next to its own executable regardless of which account runs
    /// it), and it's what makes moving/backing up a whole WGS install a matter of copying one
    /// folder. Property kept named AppDataPath for now — many existing call sites read it —
    /// but it no longer means "the AppData folder."</summary>
    static readonly string DataDir = Path.Combine(ExeDir, "WGS_Data");

    /// <summary>WGS_Data next to the exe — the same folder <see cref="AppDataPath"/> gives, without a ConfigService.</summary>
    public static string DataFolder => DataDir;

    /// <summary>Set to the old %AppData%\WGS path only when a migration actually ran this
    /// startup — App.xaml.cs uses this to decide whether to ask the user, once, whether to
    /// delete the now-unused old copy or keep it. Null on every other run (already migrated,
    /// or a fresh install with nothing to migrate).</summary>
    public string? MigratedFromPath { get; private set; }

    /// <summary>
    /// One-time migration for installs that predate this change: if the old per-user
    /// %AppData%\WGS folder has data and the new next-to-exe folder doesn't exist yet, copy it
    /// over so nothing "disappears" on first launch of the updated version. Copies rather than
    /// moves — the old folder is left alone here regardless (harmless leftover); whether to
    /// delete it is the WGS end user's call, asked once via a dialog when MigratedFromPath is set.
    ///
    /// Copies into a staging folder first and only renames it to the real DataDir on full
    /// success. This matters because Directory.Exists(DataDir) is the ONLY signal used to decide
    /// "already migrated" — if the copy loop threw partway with files landing directly in DataDir
    /// (locked file, permission denied, disk full, a long path), that partial folder would exist
    /// on every future launch too, permanently skipping migration with the rest of the old data
    /// never copied and no dialog ever shown (caught in code review, 9.9.2026).
    /// </summary>
    private void MigrateFromAppDataIfNeeded()
    {
        if (Directory.Exists(DataDir)) return; // already migrated (or a fresh install)
        var oldPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WGS");
        if (!Directory.Exists(oldPath)) return; // fresh install, nothing to migrate

        var stagingDir = DataDir + ".migrating";
        try
        {
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
            foreach (var file in Directory.EnumerateFiles(oldPath, "*", SearchOption.AllDirectories))
            {
                var rel  = Path.GetRelativePath(oldPath, file);
                var dest = Path.Combine(stagingDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
            Directory.Move(stagingDir, DataDir); // atomic rename on the same volume
            MigratedFromPath = oldPath;
        }
        catch
        {
            // Best-effort — clean up the incomplete staging copy so DataDir stays absent and the
            // next launch retries from scratch instead of silently running on partial data.
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    public string AppDataPath { get; }
    public string ServersFile { get; }
    public string SettingsFile { get; }
    public string DefaultInstallRoot { get; set; }
    public string BackupPath  { get; set; }
    public string SteamLogin    { get; set; } = string.Empty;
    public string SteamPassword { get; set; } = string.Empty;
    public bool   WebApiEnabled          { get; set; } = false;
    public int    WebApiPort             { get; set; } = 8765;
    public string WebApiToken            { get; set; } = string.Empty;
    public bool   SlaveMode              { get; set; } = false;
    public string SlaveName              { get; set; } = "This Machine";
    public bool   CrashPredictionDiscord { get; set; } = false;
    /// <summary>When true, skip the per-server CPU/RAM heuristics and only warn when system-wide RAM is critically low.</summary>
    public bool   CrashPredictionLowMemOnly { get; set; } = false;
    /// <summary>Free-RAM percentage below which the low-memory warning fires.</summary>
    public double CrashPredictionLowMemPercent { get; set; } = 5.0;
    /// <summary>When true, also warns when overall system CPU usage is critically high.</summary>
    public bool   CrashPredictionHighCpuOnly { get; set; } = false;
    /// <summary>System CPU percentage above which the high-CPU warning fires.</summary>
    public double CrashPredictionHighCpuPercent { get; set; } = 98.0;
    public bool   EnableUPnP             { get; set; } = false;
    public string SortMode               { get; set; } = "name-asc";
    /// <summary>Colour theme name (see ThemeService). Applied when WGS starts.</summary>
    public string Theme                  { get; set; } = "Default";
    public const string StartNormal = "Normal", StartMaximized = "Maximized", StartInTray = "Minimized to tray";
    public static readonly string[] StartWindowModes = [StartNormal, StartMaximized, StartInTray];
    /// <summary>How the window is shown when WGS starts (one of <see cref="StartWindowModes"/>).</summary>
    public string WindowAtStartup        { get; set; } = StartNormal;
    public bool   HasSeenOnboarding     { get; set; } = false;
    public bool   HasSeenNewGamesNotice  { get; set; } = false;
    public bool   OptimizeRamBeforeStart { get; set; } = false;
    public bool   HealthCheckEnabled     { get; set; } = true;
    public int    HealthCheckFailThreshold { get; set; } = 3;   // consecutive failures before action
    public HealthCheckAction HealthCheckAction { get; set; } = HealthCheckAction.Notify;

    /// <summary>When true, ServerViewModel/MainViewModel talk to a background WGS.ServiceHost
    /// over HTTP (RemoteServerBackend) instead of managing servers in-process (LocalServerBackend)
    /// — "service mode", the client half of issue #13 (run regardless of logged-in user). Requires
    /// an app restart to take effect (IServerBackend is a DI singleton chosen at startup).</summary>
    public bool   ServiceModeEnabled { get; set; } = false;
    /// <summary>Base URL of the WGS.ServiceHost this client talks to in service mode. Defaults to
    /// localhost — the common case where the service and this client run on the same machine.</summary>
    public string ServiceModeUrl   { get; set; } = "http://localhost:8766";
    /// <summary>Auth token for the WGS.ServiceHost's WebApiService — must match the token that
    /// service was started with.</summary>
    public string ServiceModeToken { get; set; } = string.Empty;

    /// <summary>True when this client really talks to the background service (the condition App.xaml.cs uses to pick
    /// RemoteServerBackend). In that case the service owns the server processes: this client must not start, reattach
    /// to or schedule anything itself.</summary>
    public bool UsesServiceBackend => ServiceModeEnabled && !string.IsNullOrWhiteSpace(ServiceModeUrl);

    /// <summary>True when the Web API must be started — either by user choice or slave mode.</summary>
    public bool WebApiRequired => WebApiEnabled || SlaveMode;

    public ConfigService()
    {
        MigrateFromAppDataIfNeeded();
        AppDataPath        = DataDir;
        ServersFile        = Path.Combine(AppDataPath, "servers.json");
        SettingsFile       = Path.Combine(AppDataPath, "settings.json");
        DefaultInstallRoot = Path.Combine(ExeDir, "servers");
        BackupPath         = Path.Combine(ExeDir, "backups");
        Directory.CreateDirectory(AppDataPath);
        Directory.CreateDirectory(DefaultInstallRoot);
        LoadSettings();
        Directory.CreateDirectory(BackupPath);
    }

    private record SettingsData(
        string DefaultInstallRoot,
        string SteamLogin,
        string SteamPasswordEncrypted,
        string BackupPath              = "",
        bool   WebApiEnabled           = false,
        int    WebApiPort              = 8765,
        string WebApiToken             = "",
        bool   SlaveMode               = false,
        string SlaveName               = "This Machine",
        bool   CrashPredictionDiscord  = false,
        bool   EnableUPnP             = false,
        string SortMode               = "name-asc",
        bool   CrashPredictionLowMemOnly = false,
        double CrashPredictionLowMemPercent = 5.0,
        bool   CrashPredictionHighCpuOnly = false,
        double CrashPredictionHighCpuPercent = 98.0,
        bool   HasSeenOnboarding = false,
        bool   HasSeenNewGamesNotice = false,
        bool   OptimizeRamBeforeStart = false,
        bool   HealthCheckEnabled = true,
        int    HealthCheckFailThreshold = 3,
        HealthCheckAction HealthCheckAction = HealthCheckAction.Notify,
        bool   ServiceModeEnabled = false,
        string ServiceModeUrl = "http://localhost:8766",
        string ServiceModeToken = "",
        string Theme = "Default",
        string WindowAtStartup = StartNormal);

    private void LoadSettings()
    {
        if (!File.Exists(SettingsFile)) return;
        try
        {
            var d = JsonConvert.DeserializeObject<SettingsData>(File.ReadAllText(SettingsFile));
            if (d == null) return;
            if (!string.IsNullOrEmpty(d.DefaultInstallRoot) && Directory.Exists(d.DefaultInstallRoot))
                DefaultInstallRoot = d.DefaultInstallRoot;
            if (!string.IsNullOrEmpty(d.BackupPath) && Directory.Exists(d.BackupPath))
                BackupPath = d.BackupPath;
            SteamLogin    = d.SteamLogin;
            SteamPassword = string.IsNullOrEmpty(d.SteamPasswordEncrypted)
                ? string.Empty
                : EncryptionService.Decrypt(d.SteamPasswordEncrypted);
            WebApiEnabled          = d.WebApiEnabled;
            WebApiPort             = d.WebApiPort > 0 ? d.WebApiPort : 8765;
            WebApiToken            = d.WebApiToken;
            SlaveMode              = d.SlaveMode;
            SlaveName              = string.IsNullOrEmpty(d.SlaveName) ? "This Machine" : d.SlaveName;
            CrashPredictionDiscord = d.CrashPredictionDiscord;
            EnableUPnP             = d.EnableUPnP;
            SortMode               = string.IsNullOrEmpty(d.SortMode) ? "name-asc" : d.SortMode;
            CrashPredictionLowMemOnly = d.CrashPredictionLowMemOnly;
            CrashPredictionLowMemPercent = d.CrashPredictionLowMemPercent > 0 ? d.CrashPredictionLowMemPercent : 5.0;
            CrashPredictionHighCpuOnly = d.CrashPredictionHighCpuOnly;
            CrashPredictionHighCpuPercent = d.CrashPredictionHighCpuPercent > 0 ? d.CrashPredictionHighCpuPercent : 98.0;
            HasSeenOnboarding = d.HasSeenOnboarding;
            HasSeenNewGamesNotice = d.HasSeenNewGamesNotice;
            OptimizeRamBeforeStart   = d.OptimizeRamBeforeStart;
            HealthCheckEnabled       = d.HealthCheckEnabled;
            HealthCheckFailThreshold = d.HealthCheckFailThreshold > 0 ? d.HealthCheckFailThreshold : 3;
            HealthCheckAction        = d.HealthCheckAction;
            ServiceModeEnabled = d.ServiceModeEnabled;
            ServiceModeUrl     = string.IsNullOrEmpty(d.ServiceModeUrl) ? "http://localhost:8766" : d.ServiceModeUrl;
            ServiceModeToken   = d.ServiceModeToken;
            Theme              = string.IsNullOrWhiteSpace(d.Theme) ? "Default" : d.Theme;
            WindowAtStartup    = StartWindowModes.Contains(d.WindowAtStartup) ? d.WindowAtStartup : StartNormal;
        }
        catch { }
    }

    public void Save()
    {
        var encryptedPassword = string.IsNullOrEmpty(SteamPassword)
            ? string.Empty
            : EncryptionService.Encrypt(SteamPassword);
        var d = new SettingsData(DefaultInstallRoot, SteamLogin, encryptedPassword, BackupPath,
            WebApiEnabled, WebApiPort, WebApiToken, SlaveMode, SlaveName, CrashPredictionDiscord,
            EnableUPnP, SortMode, CrashPredictionLowMemOnly, CrashPredictionLowMemPercent,
            CrashPredictionHighCpuOnly, CrashPredictionHighCpuPercent, HasSeenOnboarding,
            HasSeenNewGamesNotice, OptimizeRamBeforeStart, HealthCheckEnabled, HealthCheckFailThreshold, HealthCheckAction,
            ServiceModeEnabled, ServiceModeUrl, ServiceModeToken, Theme, WindowAtStartup);
        WriteAtomic(SettingsFile, JsonConvert.SerializeObject(d, Formatting.Indented));
    }

    /// <summary>The last list that had servers in it, written next to servers.json on every save of a non-empty list and
    /// never replaced by an empty one. Only removing the last server on purpose deletes it, so while it exists, an empty,
    /// missing or unreadable servers.json is damage and not a choice.</summary>
    private string GoodFile => Path.Combine(AppDataPath, "servers.good.json");

    public List<GameServer> LoadServers()
    {
        var list = LoadServersCore();
        if (list.Count > 0) return list;
        try
        {
            var good = TryParseServers(GoodFile);
            if (good == null) return list;
            lock (ServersLock)
            {
                if (File.Exists(ServersFile) && new FileInfo(ServersFile).Length > 2)
                {
                    Directory.CreateDirectory(HistoryDir);
                    File.Copy(ServersFile, Path.Combine(HistoryDir, $"servers-replaced-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
                    Prune(HistoryDir, "servers-replaced-*.json", 10);
                }
                WriteAtomic(ServersFile, File.ReadAllText(GoodFile));
            }
            LogListEvent($"load: servers.json was empty, missing or unreadable; {good.Count} server(s) restored from servers.good.json (saved {File.GetLastWriteTime(GoodFile):yyyy-MM-dd HH:mm:ss})");
            LoadWarning = $"The server list was empty, missing or unreadable, so WGS put your last known list back: {good.Count} server(s), " +
                          $"from the copy it saved at {File.GetLastWriteTime(GoodFile):d.M.yyyy HH:mm}. Check that they are all there. " +
                          "If you removed them yourself on purpose, remove them again in WGS.";
            return good;
        }
        catch { return list; }
    }

    private List<GameServer> LoadServersCore()
    {
        // Primary file missing or empty → try the atomic backup (.bak) left by File.Replace
        if (!File.Exists(ServersFile) || new FileInfo(ServersFile).Length == 0)
        {
            var bak = ServersFile + ".bak";
            if (File.Exists(bak) && new FileInfo(bak).Length > 0)
                try { File.Copy(bak, ServersFile, overwrite: true); } catch { }
        }
        if (!File.Exists(ServersFile))
        {
            LogListEvent("load: servers.json does not exist");
            WarnIfHistoryHasServers();
            return [];
        }
        try
        {
            var list = JsonConvert.DeserializeObject<List<GameServer>>(File.ReadAllText(ServersFile));
            if (list?.Count > 0) return list;
            LogListEvent($"load: servers.json holds an empty list ({new FileInfo(ServersFile).Length} bytes, written {File.GetLastWriteTime(ServersFile):yyyy-MM-dd HH:mm:ss})");
            WarnIfHistoryHasServers();
            return [];
        }
        catch { return RecoverUnreadableServers(); }
    }

    /// <summary>The list is empty. That can be intended, so nothing is restored by itself - but if an earlier copy had
    /// servers, say so and name it, instead of showing an empty list as if nothing had happened.</summary>
    private void WarnIfHistoryHasServers()
    {
        try
        {
            if (!Directory.Exists(HistoryDir)) return;
            var copy = new DirectoryInfo(HistoryDir).GetFiles("servers-*.json")
                .Where(f => !f.Name.StartsWith("servers-unreadable-", StringComparison.Ordinal))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault(f => TryParseServers(f.FullName) != null);
            if (copy == null) return;
            LoadWarning = $"The server list is empty, but WGS has an earlier copy with servers in it: {copy.FullName} " +
                          $"(saved {copy.LastWriteTime:d.M.yyyy HH:mm}). If you did not remove them yourself, close WGS and copy that file over " +
                          $"{ServersFile}. Do not start any server before that. (Or, with WGS open, use 'Find servers in folders' on the empty server screen: it brings the servers back from the copies.)";
        }
        catch { }
    }

    /// <summary>Every server WGS has ever had a copy of (the daily and before-empty copies, the config snapshots and the
    /// .bak), newest copy first, one entry per install folder. Used to bring a server back with its own settings.</summary>
    public List<GameServer> KnownEarlierServers()
    {
        var result = new List<GameServer>();
        try
        {
            var files = new List<FileInfo>();
            if (Directory.Exists(HistoryDir))
                files.AddRange(new DirectoryInfo(HistoryDir).GetFiles("servers-*.json")
                    .Where(f => !f.Name.StartsWith("servers-unreadable-", StringComparison.Ordinal)));
            var snapshots = Path.Combine(AppDataPath, "wgs_config_backups");
            if (Directory.Exists(snapshots))
                foreach (var d in new DirectoryInfo(snapshots).GetDirectories())
                {
                    var f = new FileInfo(Path.Combine(d.FullName, "servers.json"));
                    if (f.Exists) files.Add(f);
                }
            var bak = new FileInfo(ServersFile + ".bak");
            if (bak.Exists) files.Add(bak);
            foreach (var f in files.OrderByDescending(f => f.LastWriteTimeUtc))
                foreach (var s in TryParseServers(f.FullName) ?? [])
                    if (!string.IsNullOrWhiteSpace(s.InstallPath) && !result.Any(r => SamePath(r.InstallPath, s.InstallPath)))
                        result.Add(s);
        }
        catch { }
        return result;
    }

    public static bool SamePath(string a, string b)
        => string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Set when servers.json could not be read at load: what WGS did about it (the unreadable file is kept, and
    /// an older copy was used if there was one). The window shows it once; null when everything loaded normally.</summary>
    public string? LoadWarning { get; private set; }

    private string HistoryDir => Path.Combine(AppDataPath, "servers_history");
    private string? _unreadableSeen;
    private static readonly object ServersLock = new();

    private static List<GameServer>? TryParseServers(string path)
    {
        try
        {
            var list = JsonConvert.DeserializeObject<List<GameServer>>(File.ReadAllText(path));
            return list?.Count > 0 ? list : null;
        }
        catch { return null; }
    }

    /// <summary>servers.json exists but cannot be parsed. Returning an empty list here used to be followed by a save that
    /// wrote the empty list over the file (and over its .bak). Now the unreadable file is kept as it is, and the newest
    /// readable copy (.bak, then the history) is used instead.</summary>
    private List<GameServer> RecoverUnreadableServers()
    {
        lock (ServersLock)
        {
            string? kept = null;
            try
            {
                var info = new FileInfo(ServersFile);
                var stamp = $"{info.Length}-{info.LastWriteTimeUtc.Ticks}";
                if (_unreadableSeen != stamp)   // the service reads this file all the time: keep each unreadable version once
                {
                    _unreadableSeen = stamp;
                    Directory.CreateDirectory(HistoryDir);
                    kept = Path.Combine(HistoryDir, $"servers-unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                    File.Copy(ServersFile, kept, overwrite: true);
                    Prune(HistoryDir, "servers-unreadable-*.json", 10);
                }
            }
            catch { }

            var candidates = new List<string> { ServersFile + ".bak" };
            try
            {
                if (Directory.Exists(HistoryDir))
                    candidates.AddRange(new DirectoryInfo(HistoryDir).GetFiles("servers-*.json")
                        .Where(f => !f.Name.StartsWith("servers-unreadable-", StringComparison.Ordinal))
                        .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName));
            }
            catch { }

            foreach (var path in candidates)
            {
                if (!File.Exists(path)) continue;
                var list = TryParseServers(path);
                if (list == null) continue;
                if (kept != null)
                    LoadWarning = $"WGS could not read servers.json, so it loaded your servers from an older copy ({Path.GetFileName(path)}). " +
                                  $"The unreadable file was kept as {kept}.";
                return list;
            }

            if (kept != null)
                LoadWarning = $"WGS could not read servers.json and found no older copy to use, so the server list is empty. " +
                              $"The unreadable file was kept as {kept} - do not delete it.";
            return [];
        }
    }

    /// <summary>Saves the server list. An empty list does not replace a file that has servers in it unless
    /// <paramref name="allowEmpty"/> is set, which only removing the last server on purpose does: twice an empty list
    /// has been written over a user's servers for a reason nobody has found yet, and an empty list is never worth that.</summary>
    public void SaveServers(IEnumerable<GameServer> servers, bool allowEmpty = false)
    {
        var list = servers.ToList();
        var json = JsonConvert.SerializeObject(list, Formatting.Indented);
        lock (ServersLock)
        {
            if (list.Count == 0 && !allowEmpty && FileHasServers(ServersFile))
            {
                LogListEvent("save REFUSED: the list in memory is empty but servers.json has servers\n" + Environment.StackTrace);
                return;
            }
            if (list.Count == 0 && FileHasServers(ServersFile)) LogListEvent("save: the last server was removed, an empty list is written (allowed)");
            ArchiveServersBeforeSave(list.Count);
            WriteAtomic(ServersFile, json);
            if (list.Count > 0) { try { WriteAtomic(GoodFile, json); } catch { } }
            else { try { File.Delete(GoodFile); } catch { } }   // the last server was removed on purpose
        }
    }

    private static bool FileHasServers(string path)
    {
        try { return File.Exists(path) && Newtonsoft.Json.Linq.JArray.Parse(File.ReadAllText(path)).Count > 0; }
        catch { return false; }
    }

    private string? _lastListEvent;

    /// <summary>One line per event in WGS_Data\servers_events.log, so that the next time the list is lost the log says
    /// when and from where. An event that repeats unchanged is written once.</summary>
    private void LogListEvent(string message)
    {
        try
        {
            if (message == _lastListEvent) return;
            _lastListEvent = message;
            var path = Path.Combine(AppDataPath, "servers_events.log");
            if (File.Exists(path) && new FileInfo(path).Length > 200_000) File.Delete(path);
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] pid {Environment.ProcessId} {Environment.ProcessPath}: {message}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Keeps the previous servers.json before it is replaced: always when the new list is empty but the old one
    /// was not (the .bak is overwritten by the very next save, so this is what survives), and once a day otherwise.
    /// Never throws: a failed archive must not stop the save.</summary>
    private void ArchiveServersBeforeSave(int newCount)
    {
        try
        {
            if (!File.Exists(ServersFile)) return;
            Newtonsoft.Json.Linq.JArray old;
            try { old = Newtonsoft.Json.Linq.JArray.Parse(File.ReadAllText(ServersFile)); }
            catch (JsonException)
            {
                // Not readable as a list: keep it before it is replaced (unless it is just empty).
                if (new FileInfo(ServersFile).Length <= 2) return;
                Directory.CreateDirectory(HistoryDir);
                File.Copy(ServersFile, Path.Combine(HistoryDir, $"servers-unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
                Prune(HistoryDir, "servers-unreadable-*.json", 10);
                return;
            }
            if (old.Count == 0) return;

            Directory.CreateDirectory(HistoryDir);
            if (newCount > 0 && newCount < old.Count)
            {
                // Fewer servers than the file has: keep the longer list before it goes (removing a server is normal, losing several is not).
                File.Copy(ServersFile, Path.Combine(HistoryDir, $"servers-before-shrink-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
                Prune(HistoryDir, "servers-before-shrink-*.json", 10);
            }
            if (newCount == 0)
            {
                File.Copy(ServersFile, Path.Combine(HistoryDir, $"servers-before-empty-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
                Prune(HistoryDir, "servers-before-empty-*.json", 10);
            }
            var daily = Path.Combine(HistoryDir, $"servers-{DateTime.Now:yyyyMMdd}.json");
            if (!File.Exists(daily))
            {
                File.Copy(ServersFile, daily);
                Prune(HistoryDir, "servers-2*.json", 30);
            }
        }
        catch { }
    }

    /// <summary>Copies WGS's own data (server list, settings, dashboard users, scheduled tasks - every file directly in
    /// WGS_Data) to WGS_Data\wgs_config_backups\&lt;timestamp&gt;. The per-server backups only hold game data, so this is
    /// what protects the list itself. Keeps the 20 newest. Returns the folder, or null if nothing could be copied.</summary>
    public string? BackupWgsConfig()
    {
        try
        {
            var root = Path.Combine(AppDataPath, "wgs_config_backups");
            var dest = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(dest);
            int copied = 0;
            lock (ServersLock)
            {
                foreach (var file in Directory.GetFiles(AppDataPath))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        // Shared read: users.db may be open in the dashboard at the same moment.
                        using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var dst = new FileStream(Path.Combine(dest, name), FileMode.Create, FileAccess.Write);
                        src.CopyTo(dst);
                        copied++;
                    }
                    catch { }
                }
            }
            if (copied == 0) { try { Directory.Delete(dest, true); } catch { } return null; }
            try
            {
                foreach (var d in new DirectoryInfo(root).GetDirectories().OrderByDescending(d => d.Name).Skip(20))
                    try { d.Delete(true); } catch { }
            }
            catch { }
            return dest;
        }
        catch { return null; }
    }

    /// <summary>Same as <see cref="BackupWgsConfig"/>, but only if no copy has been made today.</summary>
    public void BackupWgsConfigDaily()
    {
        try
        {
            var root = Path.Combine(AppDataPath, "wgs_config_backups");
            var today = DateTime.Now.ToString("yyyyMMdd");
            // An empty list is not worth a daily slot: it would push out the good copies after 20 days.
            if (File.Exists(ServersFile) && new FileInfo(ServersFile).Length <= 2) return;
            if (Directory.Exists(root) && Directory.GetDirectories(root, today + "-*").Length > 0) return;
            BackupWgsConfig();
        }
        catch { }
    }

    private static void Prune(string folder, string pattern, int keep)
    {
        try
        {
            foreach (var f in new DirectoryInfo(folder).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep))
                try { f.Delete(); } catch { }
        }
        catch { }
    }

    /// <summary>Deletes the old %AppData%\WGS folder after a successful migration, if the user
    /// chose to via the one-time migration dialog. No-op if there was nothing to migrate.</summary>
    public void DeleteMigratedAppDataFolder()
    {
        if (MigratedFromPath == null) return;
        try { Directory.Delete(MigratedFromPath, recursive: true); } catch { }
        MigratedFromPath = null;
    }

    // Write to a temp file on the same volume then atomically replace — a BSOD mid-write
    // leaves the old file intact instead of producing an empty or corrupt file.
    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        var bak = path + ".bak";
        // File.Replace is a single rename syscall — atomic on NTFS
        if (File.Exists(path))
            File.Replace(tmp, path, bak);
        else
            File.Move(tmp, path);
    }
}
