using WGS.Models;

namespace WGS.Games;

public class RisingWorldPlugin : GamePluginBase, IWorkshopPlugin
{
    public override string GameId          => "risingworld";
    public override string GameName        => "Rising World";
    public override string Description     => "Open-world survival with building and exploration";
    public override string Category        => "Survival";
    public override int    SteamAppId       => 339010;
    public override int    GameStoreAppId   => 327080;
    public override int    WorkshopAppId   => 339010;

    public string ModTargetDirectory => @"mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string SteamBranch      => "unity";
    public override string Executable       => "RisingWorldServer.exe";
    public override int    DefaultPort      => 4255;
    public override int    DefaultQueryPort => 4254;
    public override int    DefaultMaxPlayers => 16;
    protected override bool FilterUnityShaderNoise => true;

    // Command-line overrides are "+Key=Value" (the server logs "ARG: Override ..." for each; checked 10.12.2026).
    public override string BuildStartArguments(GameServer s)
    {
        var args = $"-batchmode -nographics " +
                   $"+Server_Name=\"{s.ServerName.Replace("\"", "'")}\" +Server_Port={s.ServerPort} " +
                   $"+Server_QueryPort={s.QueryPort} +Settings_MaxPlayers={s.MaxPlayers}";
        if (!string.IsNullOrEmpty(s.ServerPassword)) args += $" +Server_Password=\"{s.ServerPassword.Replace("\"", "")}\"";
        // Only used when a new world is created. Earlier versions offered "default"/"creative"/"adventure".
        var mode = S(s, "gamemode", "Survival");
        args += mode.Equals("creative", StringComparison.OrdinalIgnoreCase) ? " +World_GameMode=Creative" : " +World_GameMode=Survival";
        return args;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["gamemode"] = "Survival",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "gamemode", Label = "Game mode", FieldType = ConfigFieldType.Dropdown, DefaultValue = "Survival",
                    Options = ["Survival","Creative"],
                    Description = "Used when a new world is created; an existing world keeps its mode." },
        ]);
        return fields;
    }
}
