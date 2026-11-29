using System.Security.Cryptography;
using System.Text.RegularExpressions;
using WGS.Models;

namespace WGS.Games;

public class RustPlugin : GamePluginBase, IWorkshopPlugin, IWipePlugin, IA2SQueryPlugin
{
    public override string GameId        => "rust";
    public override string GameName      => "Rust";
    public override string Description   => "Multiplayer survival with base building and PvP";
    public override string Category      => "Survival";
    public override int    SteamAppId    => 258550;
    public override int    GameStoreAppId => 252490;
    public override int    WorkshopAppId   => 252490;

    public string ModTargetDirectory => "maps";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string serverInstallPath)
    {
        if (ids.Count == 0) return string.Empty;
        var mapPath = System.IO.Path.Combine(serverInstallPath, "maps", ids[ids.Count - 1].ToString());
        return $"+server.levelurl \"" + mapPath + "\"";
    }
    public override string Executable    => "RustDedicated.exe";
    public override int    DefaultPort   => 28015;
    public override int    DefaultQueryPort => 28016;
    public override int    DefaultMaxPlayers => 100;
    public override bool   HasRcon        => true;
    // A password or port given in the custom arguments is the one the server uses. Without +rcon.port, Rust's RCON
    // listens on the game port number (TCP).
    public override int    GetRconPort(GameServer server) =>
        int.TryParse(CustomArgument(server, "rcon.port"), out var port) && port > 0 ? port
        : server.RconPort > 0 ? server.RconPort : server.ServerPort;

    public override string GetRconPassword(GameServer server) => CustomArgument(server, "rcon.password") ?? server.RconPassword;

    private static string? CustomArgument(GameServer server, string name)
    {
        var match = Regex.Match(server.CustomArgs ?? "", $@"(?<!\S)[+-]{Regex.Escape(name)}\s+(""(?<v>[^""]*)""|(?<v>\S+))", RegexOptions.IgnoreCase);
        return match.Success && match.Groups["v"].Value.Length > 0 ? match.Groups["v"].Value : null;
    }

    // Rust runs without RCON when there is no password, and then WGS cannot save and shut it down: make one.
    public override Task PreStartAsync(GameServer server)
    {
        if (string.IsNullOrWhiteSpace(server.RconPassword) && CustomArgument(server, "rcon.password") == null)
            server.RconPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        return Task.CompletedTask;
    }
    public override bool   SupportsOxide  => true;

    protected override bool FilterUnityShaderNoise => true;

    public override bool IsNoiseLine(string line) =>
        base.IsNoiseLine(line) ||
        line.StartsWith("Setting breakpad minidump") ||
        line.StartsWith("SteamInternal_SetMinidumpSteamID");

        public override string  EngineFamily                                     => RustRcon.Family;
    public override string? GetKickCommand(string p)                         => RustRcon.Kick(p);
    public override string? GetKickCommand(string p, string reason)          => RustRcon.Kick(p, reason);
    public override string? GetBanCommand(string p)                          => RustRcon.Ban(p);
    public override string? GetBanCommand(string p, string reason)           => RustRcon.Ban(p, reason);
    public override string? GetUnbanCommand(string p)                        => RustRcon.Unban(p);
    public override string? GetPlayersCommand()                              => RustRcon.Players();

    // Rust's stdin doesn't accept a stop command, so Stop always fell straight through to a hard
    // kill. "server.save" then "quit" over RCON is the documented graceful shutdown sequence —
    // killing the process directly (what every control panel does by default) skips the save and
    // risks losing progress since the last autosave.
    public override string[]? GetRconStopCommand(GameServer server) => ["server.save", "quit"];


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
    {
        var seed      = S(s, "seed", "12345");
        var worldSz   = S(s, "worldSize", "3000");
        var tickrate  = S(s, "tickRate", "30");
        var desc      = S(s, "description", "A Rust Server");
        var identity  = S(s, "identity", "server1");

        var fps = S(s, "fpsLimit", "30");

        var args = $"-batchmode -nographics +server.ip {s.ServerIp} +server.port {s.ServerPort} " +
                   $"+fps.limit {fps} " +
                   $"+server.tickrate {tickrate} +server.hostname \"{s.ServerName}\" " +
                   $"+server.maxplayers {s.MaxPlayers} +server.worldsize {worldSz} " +
                   $"+server.seed {seed} +server.identity \"{identity}\" " +
                   $"+server.description \"{desc}\" +rcon.web 1";

        // What the custom arguments set (added after these) is left to them.
        if (s.RconPort > 0 && CustomArgument(s, "rcon.port") == null)
            args += $" +rcon.port {s.RconPort}";
        if (!string.IsNullOrWhiteSpace(s.RconPassword) && CustomArgument(s, "rcon.password") == null)
            args += $" +rcon.password \"{s.RconPassword}\"";

        return args;
    }

    // IWipePlugin — Rust saves under server/<identity>/
    public IEnumerable<string> GetMapWipePaths(GameServer server)
    {
        var identity = server.GameSpecificSettings.TryGetValue("identity", out var id) ? id : "server1";
        // Procedural map + player data files (full wipe = same as map wipe for Rust)
        return [$@"server\{identity}\proceduralmap.*.map",
                $@"server\{identity}\proceduralmap.*.sav",
                $@"server\{identity}\player.blueprints.*.db",
                $@"server\{identity}\player.deaths.*.db",
                $@"server\{identity}\player.identities.*.db",
                $@"server\{identity}\player.states.*.db",
                $@"server\{identity}\player.tokens.*.db"];
    }

    public IEnumerable<string> GetFullWipePaths(GameServer server) => GetMapWipePaths(server);

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["seed"]        = "12345",
        ["worldSize"]   = "3000",
        ["tickRate"]    = "30",
        ["fpsLimit"]    = "30",
        ["description"] = "A Rust Server",
        ["identity"]    = "server1",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "seed",        Label = "World seed",        FieldType = ConfigFieldType.Number, DefaultValue = "12345" },
            new() { Key = "worldSize",   Label = "World size",        FieldType = ConfigFieldType.Slider, DefaultValue = "3000", Min = 1000, Max = 6000 },
            new() { Key = "tickRate",    Label = "Tick rate",         FieldType = ConfigFieldType.Slider, DefaultValue = "30", Min = 5, Max = 60 },
            new() { Key = "fpsLimit",    Label = "FPS limit (server)", FieldType = ConfigFieldType.Slider, DefaultValue = "30", Min = 10, Max = 256 },
            new() { Key = "description", Label = "Description",       FieldType = ConfigFieldType.Text,   DefaultValue = "A Rust Server" },
            new() { Key = "identity",    Label = "Server identity (save folder)", FieldType = ConfigFieldType.Text, DefaultValue = "server1" },
        ]);
        return fields;
    }
}
