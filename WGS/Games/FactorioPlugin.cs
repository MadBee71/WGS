using System.Diagnostics;
using System.IO;
using WGS.Models;

namespace WGS.Games;

public class FactorioPlugin : GamePluginBase
{
    public override string GameId          => "factorio";
    public override string GameName        => "Factorio";
    public override string Description     => "Factory-building and automation game with multiplayer co-op";
    public override string Category        => "Simulation";
    public override int    SteamAppId      => 427520;
    public override int    GameStoreAppId  => 427520;
    // Factorio has no separate free dedicated-server depot on Windows (unlike the Linux headless
    // tarball) — the same paid appid is used for both client and server, so anonymous SteamCMD
    // login fails with "No subscription". The user's own Steam account (which owns the game) is
    // required in WGS's Steam login settings.
    public override bool   RequiresSteamLogin => true;
    public override string Executable      => @"bin\x64\factorio.exe";
    public override string? GetWorkingDirectory(GameServer server) => server.InstallPath;
    public override int    DefaultPort     => 34197;
    public override int    DefaultQueryPort => 34197;
    public override int    DefaultMaxPlayers => 32;

    // Factorio has no stop/shutdown console command of its own — but its built-in "/quit" chat
    // command (typed into the server's stdin console) does exactly that: saves and exits cleanly
    // ("Quitting: remote-quit." in the log), same as any other stdin-based GetStopCommand. Without
    // this, Stop had nothing to send and fell straight through to a hard kill (DatBrokeBoi,
    // Discord forum, 19.9.2026 — confirmed working manually via the in-app console, just never
    // wired into the Stop button).
    public override string? GetStopCommand(GameServer server) => "/quit";
    public override int StopCommandTimeoutSeconds => 90; // saves the world first

    public override async Task PreStartAsync(GameServer s)
    {
        var savePath = Path.Combine(s.InstallPath, "saves", "dedicated.zip");
        if (!File.Exists(savePath))
        {
            Directory.CreateDirectory(Path.Combine(s.InstallPath, "saves"));
            await CreateSaveAsync(s.InstallPath, savePath);
        }

        WriteManagedConfig(Path.Combine(s.InstallPath, "server-settings.json"), SettingsTemplate, text => ApplySettings(text, s));
    }

    private static async Task CreateSaveAsync(string installPath, string savePath)
    {
        var exe = Path.Combine(installPath, @"bin\x64\factorio.exe");
        if (!File.Exists(exe)) return; // not installed yet — PreStartAsync runs again on next start attempt

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--create \"{savePath}\"",
            WorkingDirectory = installPath,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        try
        {
            using var proc = Process.Start(psi);
            if (proc != null)
                await Task.Run(() => proc.WaitForExit(120_000));
        }
        catch { /* save creation failed — server start will surface the real error */ }
    }

    private string ApplySettings(string text, GameServer s) => ConfigText.Json(text, json =>
    {
        json["name"]          = string.IsNullOrWhiteSpace(s.ServerName) ? "WGS Factorio Server" : s.ServerName;
        json["max_players"]   = s.MaxPlayers;
        json["game_password"] = s.ServerPassword ?? "";
        if (json["visibility"] is not System.Text.Json.Nodes.JsonObject visibility) json["visibility"] = visibility = new();
        visibility["public"] = S(s, "public", "false") == "true";
    });

    // "password" belongs to "username" (the factorio.com account), so it is left for the owner to fill in.
    private const string SettingsTemplate =
        """
        {
          "description": "",
          "tags": [],
          "visibility": { "public": false, "lan": true },
          "username": "",
          "password": "",
          "require_user_verification": true,
          "max_upload_in_kilobytes_per_second": 0,
          "max_upload_slots": 5,
          "minimum_latency_in_ticks": 0,
          "ignore_player_limit_for_returning_players": false,
          "allow_commands": "admins-only",
          "autosave_interval": 10,
          "autosave_slots": 5,
          "afk_autokick_interval": 0,
          "auto_pause": false,
          "only_admins_can_pause_the_game": true,
          "autosave_only_on_server": true,
          "non_blocking_saving": false
        }
        """;

    public override string BuildStartArguments(GameServer s)
    {
        var savePath = Path.Combine(s.InstallPath, "saves", "dedicated.zip");
        return $"--start-server \"{savePath}\" --port {s.ServerPort} --server-settings \"{s.InstallPath}\\server-settings.json\"";
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["public"] = "false",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "public", Label = "Public server listing", FieldType = ConfigFieldType.Toggle, DefaultValue = "false",
                    Description = "List this server on Factorio's public server browser (requires a valid Factorio.com account configured in-game)." },
        ]);
        return fields;
    }
}
