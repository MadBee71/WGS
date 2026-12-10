using WGS.Models;

namespace WGS.Games;

public class InsurgencySandstormPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "sandstorm";
    public override string GameName        => "Insurgency: Sandstorm";
    public override string Description     => "Tactical close-quarters FPS with cooperative and PvP modes";
    public override string Category        => "FPS";
    public override int    SteamAppId      => 581330;
    public override int    GameStoreAppId  => 581320;
    public override int    WorkshopAppId   => 581320;

    public string ModTargetDirectory => @"Insurgency/Content/Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => "InsurgencyServer.exe";
    public override int    DefaultPort     => 27102;
    public override int    DefaultQueryPort => 27131;
    public override int    DefaultMaxPlayers => 28;
    public override bool   HasRcon         => true;

        public override string  EngineFamily                                     => SourceRcon.Family;
        // Insurgency: Sandstorm has no classic "stats" reply (FPS column) - no tick rate over RCON.
        public override IReadOnlyList<string> GetTickRateCommands(GameServer server) => [];
    public override string? GetKickCommand(string p)                         => SourceRcon.Kick(p);
    public override string? GetKickCommand(string p, string reason)          => SourceRcon.Kick(p, reason);
    public override string? GetBanCommand(string p)                          => SourceRcon.Ban(p);
    public override string? GetBanCommand(string p, string reason)           => SourceRcon.Ban(p, reason);
    public override string? GetUnbanCommand(string p)                        => SourceRcon.Unban(p);
    public override string? GetPlayersCommand()                              => SourceRcon.Players();


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
    {
        var map      = S(s, "map",      "Farmhouse");
        var scenario = S(s, "scenario", "Scenario_Farmhouse_Checkpoint_Security");
        // Checked on the real server with A2S: the player limit and the password go in the map URL (?MaxPlayers=, ?Password=),
        // the name is -Hostname=. "-MaxPlayers=" and "-Password=" as separate switches are ignored (max stayed 32, no password).
        var pw   = string.IsNullOrEmpty(s.ServerPassword) ? "" : $"?Password={s.ServerPassword.Replace("\"", "").Replace(" ", "")}";
        var name = (string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName).Replace("\"", "'");
        return $"{map}?Scenario={scenario}?MaxPlayers={Math.Max(1, s.MaxPlayers)}{pw} -Port={s.ServerPort} -QueryPort={s.QueryPort} -Hostname=\"{name}\" -log";
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["map"]      = "Farmhouse",
        ["scenario"] = "Scenario_Farmhouse_Checkpoint_Security",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "map",      Label = "Map",      FieldType = ConfigFieldType.Text, DefaultValue = "Farmhouse" },
            new() { Key = "scenario", Label = "Scenario", FieldType = ConfigFieldType.Text, DefaultValue = "Scenario_Farmhouse_Checkpoint_Security" },
        ]);
        return fields;
    }
}
