using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using WGS.Models;

namespace WGS.Games;

public class OpenTTDPlugin : GamePluginBase
{
    private static readonly HttpClient _http = CreateHttpClient();
    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WGS-WindowsGameServer/1.0");
        return http;
    }

    public override string GameId          => "openttd";
    public override string GameName        => "OpenTTD";
    public override string Description     => "Open-source remake of Transport Tycoon Deluxe with online multiplayer";
    public override string Category        => "Simulation";
    public override int    SteamAppId      => 0; // free, open source — downloaded directly from openttd.org
    public override string Executable      => "openttd.exe";
    public override int    DefaultPort     => 3979;
    public override int    DefaultQueryPort => 3979;
    public override int    DefaultMaxPlayers => 25;

    public override async Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server)
    {
        try
        {
            var json = await _http.GetStringAsync("https://api.github.com/repos/OpenTTD/OpenTTD/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString();
            if (string.IsNullOrWhiteSpace(tag)) return null;
            // Binaries are published on openttd.org's own CDN, not as GitHub release assets.
            var url = $"https://cdn.openttd.org/openttd-releases/{tag}/openttd-{tag}-windows-win64.zip";
            return (tag, url);
        }
        catch { return null; }
    }

    // The official zip has no graphics set, and without one the server does not start (it shows an error box).
    // OpenGFX is the free set OpenTTD's own documentation points to; it is read straight from its .tar.
    public override async Task PostInstallAsync(GameServer server, Action<string> log)
    {
        var baseset = Path.Combine(server.InstallPath, "baseset");
        if (Directory.Exists(baseset) && Directory.EnumerateFiles(baseset).Select(Path.GetFileName).Any(n =>
                n!.StartsWith("opengfx", StringComparison.OrdinalIgnoreCase) || n.Equals("trg1r.grf", StringComparison.OrdinalIgnoreCase)))
            return;
        log("[OpenTTD] No graphics set installed - downloading OpenGFX...");
        try
        {
            var zip = await _http.GetByteArrayAsync("https://cdn.openttd.org/opengfx-releases/7.1/opengfx-7.1-all.zip");
            using var archive = new ZipArchive(new MemoryStream(zip));
            var tar = archive.Entries.First(e => e.Name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase));
            Directory.CreateDirectory(baseset);
            tar.ExtractToFile(Path.Combine(baseset, tar.Name), overwrite: true);
            log("[OpenTTD] OpenGFX installed.");
        }
        catch (Exception ex) { log("[OpenTTD] Could not install OpenGFX: " + ex.Message + " - put a graphics set into the baseset folder."); }
    }

    public override Task PreStartAsync(GameServer s)
    {
        WriteManagedConfig(Path.Combine(s.InstallPath, "openttd.cfg"), "[network]\nserver_advertise = false",
            text => ConfigText.Ini(text, "network",
                ("server_port", s.ServerPort.ToString()),
                ("server_name", string.IsNullOrWhiteSpace(s.ServerName) ? "WGS OpenTTD Server" : s.ServerName),
                ("max_clients", s.MaxPlayers.ToString()),
                ("server_password", s.ServerPassword ?? "")));
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s) => "-D";

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
