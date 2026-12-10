using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using WGS.Models;

namespace WGS.Games;

public class Schedule1Plugin : GamePluginBase, IA2SQueryPlugin
{
    private static readonly HttpClient _http = new();

    public override string GameId           => "schedule1";
    public override string GameName         => "Schedule I";
    public override string Description      => "Dedicated server via DedicatedServerMod — Steam login required to install the game";
    public override string Category         => "Survival";
    public override int    SteamAppId       => 3164500;
    public override int    GameStoreAppId   => 3164500;
    public override string Executable       => "Schedule I.exe";
    public override int    DefaultPort      => 38465;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 16;
    public override bool   RequiresSteamLogin => true;

    // S1DS reads console commands from stdin (--stdio-console); "shutdown" saves and exits ("stop" is ignored).
    public override string? GetStopCommand(GameServer server) => "shutdown";
    public override int StopCommandTimeoutSeconds => 60;

    public override string BuildStartArguments(GameServer s)
        => "--batchmode --nographics --dedicated-server --stdio-console";

    public override async Task PostInstallAsync(GameServer server, Action<string> log)
    {
        await ApplyDedicatedServerModAsync(server, log);
        WriteSteamAppId(server.InstallPath);
    }

    public override async Task PostUpdateAsync(GameServer server, Action<string> log)
    {
        // Reapply the mod after a game update (the game files are refreshed but mod DLLs survive
        // only if they weren't overwritten; reapplying is safe since the zip just overlays Mods/).
        await ApplyDedicatedServerModAsync(server, log);
        WriteSteamAppId(server.InstallPath);
    }

    public override Task PreStartAsync(GameServer s)
    {
        WriteSteamAppId(s.InstallPath);
        // The mod keeps its config in UserData\server_config.toml (generated on first boot). Before that exists
        // WGS writes a first version next to the exe; once the mod's own file exists WGS only syncs the keys
        // it manages, so other settings (save path, permissions) are left alone.
        var userCfg = Path.Combine(s.InstallPath, "UserData", "server_config.toml");
        if (File.Exists(userCfg)) SyncConfig(userCfg, s);
        else WriteConfigIfMissing(Path.Combine(s.InstallPath, "server_config.toml"), BuildConfig(s));
        return Task.CompletedTask;
    }

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();

    private static string TomlStr(string v) => "'" + v.Replace("'", "''") + "'";

    /// <summary>Sets the keys WGS manages inside an existing server_config.toml; keeps everything else.</summary>
    internal static void SyncConfig(string path, GameServer s)
    {
        var lines = File.ReadAllLines(path).ToList();
        void Set(string section, string key, string value)
        {
            int sec = lines.FindIndex(l => l.Trim().Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase));
            if (sec < 0) { lines.Add(""); lines.Add("[" + section + "]"); lines.Add($"{key} = {value}"); return; }
            int end = lines.FindIndex(sec + 1, l => l.TrimStart().StartsWith("["));
            if (end < 0) end = lines.Count;
            for (int i = sec + 1; i < end; i++)
            {
                var t = lines[i].TrimStart();
                if (t.StartsWith(key, StringComparison.OrdinalIgnoreCase) && t.Substring(key.Length).TrimStart().StartsWith("="))
                { lines[i] = $"{key} = {value}"; return; }
            }
            lines.Insert(sec + 1, $"{key} = {value}");
        }
        Set("server", "serverName", TomlStr(string.IsNullOrWhiteSpace(s.ServerName) ? "Schedule I Server" : s.ServerName));
        Set("server", "serverPort", (s.ServerPort > 0 ? s.ServerPort : 38465).ToString());
        Set("server", "maxPlayers", (s.MaxPlayers > 0 ? s.MaxPlayers : 16).ToString());
        Set("server", "serverPassword", TomlStr(s.ServerPassword ?? ""));
        Set("authentication", "steamGameServerQueryPort", (s.QueryPort > 0 ? s.QueryPort : 27016).ToString());
        var tmp = path + ".wgs-tmp";
        File.WriteAllText(tmp, string.Join(Environment.NewLine, lines) + Environment.NewLine, new System.Text.UTF8Encoding(false));
        IniEdit.BackupOnce(path);
        File.Move(tmp, path, true);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static void WriteSteamAppId(string installPath)
    {
        var path = Path.Combine(installPath, "steam_appid.txt");
        if (!File.Exists(path))
            File.WriteAllText(path, "3164500");
    }

    private static string BuildConfig(GameServer s) =>
        $"""
        [server]
        serverName = '{(string.IsNullOrWhiteSpace(s.ServerName) ? "Schedule I Server" : s.ServerName).Replace("'", "''")}'
        maxPlayers = {(s.MaxPlayers > 0 ? s.MaxPlayers : 16)}
        serverPort = {(s.ServerPort > 0 ? s.ServerPort : 38465)}
        serverPassword = '{s.ServerPassword.Replace("'", "''")}'

        [storage]
        saveGamePath = ''

        [authentication]
        authProvider = 'SteamGameServer'
        authTimeoutSeconds = 60
        steamGameServerLogOnAnonymous = true
        steamGameServerQueryPort = {(s.QueryPort > 0 ? s.QueryPort : 27016)}
        steamGameServerMode = 'Authentication'

        [messaging]
        messagingBackend = 'FishNetRpc'

        [gameplay]
        pauseGameWhenEmpty = true

        [autosave]
        autoSaveEnabled = true
        autoSaveIntervalMinutes = 5

        [performance]
        targetFrameRate = 60
        vSyncCount = 0
        """;

    /// <summary>S1DS needs MelonLoader (its package does not include it). Installed once (version.dll is the proxy).</summary>
    private static async Task EnsureMelonLoaderAsync(GameServer server, Action<string> log)
    {
        if (File.Exists(Path.Combine(server.InstallPath, "version.dll")) &&
            Directory.Exists(Path.Combine(server.InstallPath, "MelonLoader"))) return;
        log("[WGS] Fetching MelonLoader (needed by the dedicated server mod)...");
        string url = "";
        using (var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/LavaGang/MelonLoader/releases/latest"))
        {
            req.Headers.Add("User-Agent", "WindowsGameServer");
            using var resp = await _http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
                if ((asset.GetProperty("name").GetString() ?? "").Equals("MelonLoader.x64.zip", StringComparison.OrdinalIgnoreCase))
                { url = asset.GetProperty("browser_download_url").GetString() ?? ""; break; }
        }
        if (url.Length == 0) throw new InvalidOperationException("MelonLoader.x64.zip not found in the latest MelonLoader release.");
        var zipPath = Path.Combine(server.InstallPath, "_wgs_melonloader.zip");
        try
        {
            await File.WriteAllBytesAsync(zipPath, await _http.GetByteArrayAsync(url));
            ZipFile.ExtractToDirectory(zipPath, server.InstallPath, overwriteFiles: true);
            log("[WGS] MelonLoader installed. The first start is slow while MelonLoader prepares the game files.");
        }
        finally { if (File.Exists(zipPath)) File.Delete(zipPath); }
    }

    private static async Task ApplyDedicatedServerModAsync(GameServer server, Action<string> log)
    {
        await EnsureMelonLoaderAsync(server, log);
        // IL2CPP builds have GameAssembly.dll; Mono builds do not.
        var assetName = File.Exists(Path.Combine(server.InstallPath, "GameAssembly.dll")) ? "Il2cpp_Server.zip" : "Mono-Server.zip";
        log("[WGS] Fetching latest DedicatedServerMod release...");

        string tag, downloadUrl;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                "https://api.github.com/repos/ifBars/S1DedicatedServers/releases/latest");
            req.Headers.Add("User-Agent", "WindowsGameServer");
            using var resp = await _http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            tag = root.GetProperty("tag_name").GetString() ?? "unknown";

            // Prefer Mono-Server.zip (runs on Windows without IL2CPP prerequisites)
            downloadUrl = "";
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? "";
                    break;
                }
            }

            if (string.IsNullOrEmpty(downloadUrl))
                throw new InvalidOperationException(assetName + " not found in release assets.");
        }
        catch (Exception ex)
        {
            log($"[ERR] Failed to fetch DedicatedServerMod release info: {ex.Message}");
            throw;
        }

        log($"[WGS] Downloading DedicatedServerMod {tag} ({assetName})...");

        var zipPath = Path.Combine(server.InstallPath, "_wgs_s1mod.zip");
        try
        {
            var bytes = await _http.GetByteArrayAsync(downloadUrl);
            await File.WriteAllBytesAsync(zipPath, bytes);

            log("[WGS] Applying DedicatedServerMod...");
            ZipFile.ExtractToDirectory(zipPath, server.InstallPath, overwriteFiles: true);
            log($"[WGS] DedicatedServerMod {tag} applied.");
        }
        finally
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
        }
    }
}
