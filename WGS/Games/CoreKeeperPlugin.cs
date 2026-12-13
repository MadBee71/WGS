using WGS.Models;

namespace WGS.Games;

public class CoreKeeperPlugin : GamePluginBase, IWorkshopPlugin
{
    public override string GameId          => "corekeeper";
    public override string GameName        => "Core Keeper";
    public override string Description     => "Underground exploration and crafting survival with co-op";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1963720;
    public override int    GameStoreAppId  => 1621690;
    public override int    WorkshopAppId   => 1621260;

    public string ModTargetDirectory => @"BepInEx/plugins";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => "Launch.bat";
    public override int    DefaultPort     => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 8;

    protected override bool FilterUnityShaderNoise => true;

    // The arguments go through Launch.bat and Launch.ps1, which drop quotation marks: a value with spaces or symbols
    // cannot be passed (a quoted one stops the script from starting the server), so only plain words are sent.
    public override string BuildStartArguments(GameServer s)
    {
        var args = $"-batchmode -nographics -port {s.ServerPort} -queryport {s.QueryPort} -maxplayers {s.MaxPlayers}";
        if (IsPlainWord(s.ServerName)) args += $" -worldname {s.ServerName}";
        if (IsPlainWord(s.ServerPassword)) args += $" -password {s.ServerPassword}";
        return args;
    }

    private static bool IsPlainWord(string? v) =>
        !string.IsNullOrEmpty(v) && v.Length <= 28 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        const string rule = "Used only as one word of letters, numbers, - and _ (up to 28 characters).";
        foreach (var field in fields.Where(f => f.Key is "serverName" or "serverPass")) field.Description = rule;
        return fields;
    }
}
