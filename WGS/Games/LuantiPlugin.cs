using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using WGS.Models;

namespace WGS.Games;

public class LuantiPlugin : GamePluginBase
{
    private static readonly HttpClient _http = CreateHttpClient();
    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WGS-WindowsGameServer/1.0");
        return http;
    }

    public override string GameId          => "luanti";
    public override string GameName        => "Luanti (Minetest)";
    public override string Description     => "Open-source voxel game engine with easy modding — formerly known as Minetest";
    public override string Category        => "Sandbox";
    public override int    SteamAppId      => 0; // free, open source — downloaded directly from GitHub releases
    public override string Executable      => @"bin\luanti.exe";
    public override string? GetWorkingDirectory(GameServer server) => server.InstallPath;
    public override int    DefaultPort     => 30000;
    public override int    DefaultQueryPort => 30000;
    public override int    DefaultMaxPlayers => 16;

    // Luanti's release asset filename embeds the version number (e.g. luanti-5.17.0-win64.zip),
    // so it must be looked up per release rather than guessed as a fixed "latest/download" URL.
    public override async Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server)
    {
        try
        {
            var json = await _http.GetStringAsync("https://api.github.com/repos/luanti-org/luanti/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "unknown";
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Contains("win64", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip"))
                    return (tag, asset.GetProperty("browser_download_url").GetString()!);
            }
            return null;
        }
        catch { return null; }
    }

    // Since 5.8.0 Luanti ships without any game, and a server can't start without one. After the engine is
    // installed, fetch Minetest Game (the classic default) into games\ if no game is there yet.
    public override async Task PostInstallAsync(GameServer server, Action<string> log)
    {
        var games = Path.Combine(server.InstallPath, "games");
        if (Directory.Exists(games) && Directory.GetDirectories(games).Any(d => File.Exists(Path.Combine(d, "game.conf")))) return;
        log("[Luanti] No game installed - downloading Minetest Game...");
        var tmp = Path.Combine(server.InstallPath, "_wgs_game");
        try
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            var zip = Path.Combine(tmp, "game.zip");
            await File.WriteAllBytesAsync(zip, await _http.GetByteArrayAsync("https://github.com/luanti-org/minetest_game/archive/refs/heads/master.zip"));
            ZipFile.ExtractToDirectory(zip, Path.Combine(tmp, "x"));
            var top = Directory.GetDirectories(Path.Combine(tmp, "x")).Single();
            Directory.CreateDirectory(games);
            var dest = Path.Combine(games, "minetest_game");
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            Directory.Move(top, dest);
            log("[Luanti] Minetest Game installed.");
        }
        catch (Exception ex) { log("[Luanti] Could not install Minetest Game: " + ex.Message + " - put a game from content.luanti.org into the games folder."); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    // Luanti reads minetest.conf from the install folder; a conf that was not created by WGS is left alone.
    public override Task PreStartAsync(GameServer s)
    {
        WriteManagedConfig(Path.Combine(s.InstallPath, "minetest.conf"), "", text =>
        {
            if (!string.IsNullOrWhiteSpace(s.ServerName))
                text = ConfigText.Line(text, "server_name", "server_name = " + IniEdit.Clean(s.ServerName));
            text = ConfigText.Line(text, "max_users", "max_users = " + s.MaxPlayers);
            // Luanti has no server password; this is the password a new player account must use.
            return ConfigText.Line(text, "default_password", "default_password = " + IniEdit.Clean(s.ServerPassword));
        });
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s)
        => $"--server --port {s.ServerPort} --gameid {S(s, "gameId", "minetest")} --worldname \"{S(s, "worldName", "world")}\"";

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["worldName"] = "world",
        ["gameId"]    = "minetest",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "worldName", Label = "World name", FieldType = ConfigFieldType.Text, DefaultValue = "world" },
            new() { Key = "gameId", Label = "Game", FieldType = ConfigFieldType.Text, DefaultValue = "minetest",
                    Description = "The game to run (folder name in the server's games folder, without the _game ending). WGS installs Minetest Game (id: minetest) automatically; other games come from content.luanti.org." },
        ]);
        return fields;
    }
}
