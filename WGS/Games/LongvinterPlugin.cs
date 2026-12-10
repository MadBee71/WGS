using System.IO;
using WGS.Models;

namespace WGS.Games;

public class LongvinterPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "longvinter";
    public override string GameName        => "Longvinter";
    public override string Description     => "Multiplayer open-world survival on snowy islands";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1639880;
    public override int    GameStoreAppId  => 1634960;
    public override int    WorkshopAppId   => 1639880;

    public string ModTargetDirectory => @"Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => @"Longvinter\Binaries\Win64\LongvinterServer-Win64-Shipping.exe";
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 32;

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
        => $"LongvinterServer -Port={s.ServerPort} -QueryPort={s.QueryPort} " +
           $"-MaxPlayers={s.MaxPlayers}";

    // The server reads its name, password, player limit, tag and community link from
    // Longvinter\Saved\Config\WindowsServer\Game.ini (the game ships a Game.ini.default next to it). Checked against the
    // server files (build of 10.12.2026). WGS writes these keys and keeps the rest of the file.
    public static string GameIni(GameServer s) => Path.Combine(s.InstallPath, "Longvinter", "Saved", "Config", "WindowsServer", "Game.ini");
    private const string SessionSection = "/game/blueprints/server/gi_advancedsessions.gi_advancedsessions_c";

    public override Task PreStartAsync(GameServer s)
    {
        var file = GameIni(s);
        IniEdit.Apply(file, file + ".default", lines =>
        {
            IniEdit.Set(lines, SessionSection, "ServerName", IniEdit.Clean(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName));
            IniEdit.Set(lines, SessionSection, "MaxPlayers", Math.Max(1, s.MaxPlayers).ToString());
            // A password is written only when one is set here, so one that exists in the file is not wiped by an empty field.
            if (!string.IsNullOrEmpty(s.ServerPassword)) IniEdit.Set(lines, SessionSection, "Password", IniEdit.Clean(s.ServerPassword));
            var tag = IniEdit.Clean(S(s, "serverTag", "none")).Trim();
            IniEdit.Set(lines, SessionSection, "Tag", tag.Length == 0 ? "none" : tag);
            var web = IniEdit.Clean(S(s, "communityWebsite", "")).Trim();
            if (web.Length > 0) IniEdit.Set(lines, SessionSection, "CommunityWebsite", web);
        });
        return Task.CompletedTask;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["serverTag"] = "none",
        ["communityWebsite"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "serverTag",         Label = "Server tag",      FieldType = ConfigFieldType.Text, DefaultValue = "none" },
            new() { Key = "communityWebsite",   Label = "Community URL",   FieldType = ConfigFieldType.Text, DefaultValue = "" },
        ]);
        return fields;
    }
}
