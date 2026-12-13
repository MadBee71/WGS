using System.IO;
using WGS.Models;

namespace WGS.Games;

public class KillingFloor2Plugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "kf2";
    public override string GameName        => "Killing Floor 2";
    public override string Description     => "Co-op survival horror shooter against waves of Zeds";
    public override string Category        => "FPS";
    public override int    SteamAppId      => 232130;
    public override int    GameStoreAppId  => 232090;
    public override int    WorkshopAppId   => 232090;

    public string ModTargetDirectory => @"KFGame/BrewedPC/Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => @"Binaries\Win64\KFServer.exe";
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultSteamPort => 20560;
    public override int    DefaultMaxPlayers => 6;
    // Verified 9.10.2026: the dedicated server (app 232130) downloads with an anonymous SteamCMD login.
    public override bool   RequiresSteamLogin => false;
    public override bool   HasRcon         => true;

        public override string  EngineFamily                                     => UnrealRcon.Family;
    public override string? GetKickCommand(string p)                         => UnrealRcon.Kick(p);
    public override string? GetKickCommand(string p, string reason)          => UnrealRcon.Kick(p, reason);
    public override string? GetBanCommand(string p)                          => UnrealRcon.Ban(p);
    public override string? GetBanCommand(string p, string reason)           => UnrealRcon.Ban(p, reason);
    public override string? GetUnbanCommand(string p)                        => UnrealRcon.Unban(p);
    public override string? GetPlayersCommand()                              => UnrealRcon.Players();


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    // The server writes PCServer-KFGame.ini itself on its first start.
    private static string ConfigPath(GameServer s) => Path.Combine(s.InstallPath, "KFGame", "Config", "PCServer-KFGame.ini");

    private static string Apply(string text, GameServer s) => ConfigText.Ini(
        ConfigText.Ini(text, "Engine.GameReplicationInfo", ("ServerName", s.ServerName)),
        "Engine.AccessControl", ("GamePassword", s.ServerPassword ?? ""));

    public override Task OnNewInstallAsync(GameServer s)
    {
        if (!File.Exists(ConfigPath(s))) WriteManagedConfig(ConfigPath(s), "", t => Apply(t, s));
        return Task.CompletedTask;
    }

    public override Task PreStartAsync(GameServer s)
    {
        if (File.Exists(ConfigPath(s))) WriteManagedConfig(ConfigPath(s), "", t => Apply(t, s));
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s)
    {
        var map  = S(s, "map",        "KF-BioticsLab");
        var diff = S(s, "difficulty", "2");
        var len  = S(s, "gameLength", "1");
        return $"{map}?game=KFGameContent.KFGameInfo_Survival?difficulty={diff}?GameLength={len} -Port={s.ServerPort} -QueryPort={s.QueryPort}";
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["map"]        = "KF-BioticsLab",
        ["difficulty"] = "2",
        ["gameLength"] = "1",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "map",        Label = "Map",         FieldType = ConfigFieldType.Text,     DefaultValue = "KF-BioticsLab" },
            new() { Key = "difficulty", Label = "Difficulty",  FieldType = ConfigFieldType.Dropdown, DefaultValue = "2",
                    Options = ["0 - Normal", "1 - Hard", "2 - Suicidal", "3 - Hell on Earth"] },
            new() { Key = "gameLength", Label = "Game Length", FieldType = ConfigFieldType.Dropdown, DefaultValue = "1",
                    Options = ["0 - Short", "1 - Medium", "2 - Long"] },
        ]);
        return fields;
    }
}
