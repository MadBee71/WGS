using System.IO;
using WGS.Models;

namespace WGS.Games;

public class VeinPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "vein";
    public override string GameName        => "Vein";
    public override string Description     => "Open world survival dedicated server";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 2131400;
    public override int    WorkshopAppId   => 2131400;

    public string ModTargetDirectory => @"Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override int    GameStoreAppId  => 2131400;
    public override string Executable      => @"Vein\Binaries\Win64\VeinServer-Win64-Test.exe";
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 16;
    public override bool   HasRcon         => true;

    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
        => $"-Port={s.ServerPort} -QueryPort={s.QueryPort} -multihome={s.ServerIp} -log";

    // Name, password, player limit and admins come from Vein\Saved\Config\WindowsServer\Game.ini (section names and keys
    // are in the server binary). WGS writes the keys it has fields for and keeps the rest of the file.
    public static string GameIni(GameServer s) => Path.Combine(s.InstallPath, "Vein", "Saved", "Config", "WindowsServer", "Game.ini");
    private const string SessionSection = "/Script/Vein.VeinGameSession";

    public override Task PreStartAsync(GameServer s)
    {
        IniEdit.Apply(GameIni(s), null, lines =>
        {
            var name = IniEdit.Clean(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName).Replace("\"", "'");
            IniEdit.Set(lines, SessionSection, "ServerName", $"\"{name}\"");
            IniEdit.Set(lines, SessionSection, "MaxPlayers", Math.Max(1, s.MaxPlayers).ToString());
            // The password is the one in the general settings; the old separate field is used when that is empty.
            var pw = !string.IsNullOrEmpty(s.ServerPassword) ? s.ServerPassword : S(s, "serverPassword", "");
            if (pw.Length > 0) IniEdit.Set(lines, SessionSection, "Password", IniEdit.Clean(pw));
            var super = IniEdit.Clean(S(s, "superAdminSteamIds", "")).Trim();
            if (super.Length > 0) IniEdit.SetMany(lines, SessionSection, "SuperAdminSteamIDs", SplitIds(super));
            var admins = IniEdit.Clean(S(s, "adminSteamIds", "")).Trim();
            if (admins.Length > 0) IniEdit.SetMany(lines, SessionSection, "AdminSteamIDs", SplitIds(admins));
        });
        return Task.CompletedTask;
    }

    // The server reads an array: one line per ID ("a,b" on one line is taken as a single ID).
    private static IEnumerable<string> SplitIds(string v)
        => v.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct();

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["superAdminSteamIds"] = "",
        ["adminSteamIds"]      = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "superAdminSteamIds", Label = "Super admin Steam IDs", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "SteamID64 of the people who get full admin rights. Several: separate with commas." },
            new() { Key = "adminSteamIds", Label = "Admin Steam IDs", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "SteamID64 of the people who get admin rights. Several: separate with commas." },
        ]);
        return fields;
    }
}
