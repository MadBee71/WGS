using System.IO;
using WGS.Models;
using WGS.Services;

namespace WGS.Games;

public class ASTRONEERPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "astroneer";
    public override string GameName        => "ASTRONEER";
    public override string Description     => "Space exploration and base-building co-op";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 728470;
    public override int    GameStoreAppId  => 361420;
    public override int    WorkshopAppId   => 728470;

    public string ModTargetDirectory => @"Mods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => @"Astro\Binaries\Win64\AstroServer-Win64-Shipping.exe";
    public override int    DefaultPort      => 7777;
    public override int    DefaultQueryPort => 7777;
    public override int    DefaultMaxPlayers => 4;
    public override bool   UseCtrlCStop      => true;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    internal static string SavedDir(GameServer s)  => Path.Combine(s.InstallPath, "Astro", "Saved");
    internal static string ConfigDir(GameServer s) => Path.Combine(SavedDir(s), "Config", "WindowsServer");

    // The server takes its name, password, owner and port from AstroServerSettings.ini and Engine.ini, not from the
    // command line.
    public override string BuildStartArguments(GameServer s) => "-log";

    // With an empty PublicIP the server shuts itself down about 15 seconds after start, without any message.
    public override async Task PreStartAsync(GameServer s)
    {
        Directory.CreateDirectory(ConfigDir(s));

        var publicIp = S(s, "publicIp", "").Trim();
        if (publicIp.Length == 0)
            publicIp = (await PortCheckerService.GetExternalIpAsync())?.ToString() ?? "";

        var settings = Path.Combine(ConfigDir(s), "AstroServerSettings.ini");
        var lines = File.Exists(settings) ? File.ReadAllLines(settings).ToList() : [];
        const string section = "/Script/Astro.AstroServerSettings";
        if (publicIp.Length > 0) SetIni(lines, section, "PublicIP", publicIp);
        SetIni(lines, section, "ServerName", Clean(s.ServerName));
        SetIni(lines, section, "ServerPassword", Clean(s.ServerPassword ?? ""));
        var owner = S(s, "ownerName", "").Trim();
        if (owner.Length > 0) SetIni(lines, section, "OwnerName", Clean(owner));
        var save = S(s, "activeSave", "").Trim();
        if (save.Length > 0) SetIni(lines, section, "ActiveSaveFileDescriptiveName", Clean(save));
        File.WriteAllLines(settings, lines);

        var engine = Path.Combine(ConfigDir(s), "Engine.ini");
        var engineLines = File.Exists(engine) ? File.ReadAllLines(engine).ToList() : [];
        SetIni(engineLines, "URL", "Port", s.ServerPort.ToString());
        File.WriteAllLines(engine, engineLines);
    }

    public override string? ValidateBeforeStart(GameServer s) => null;

    private static string Clean(string v) => v.Replace("\r", "").Replace("\n", "");

    private static void SetIni(List<string> lines, string section, string key, string value)
    {
        var start = lines.FindIndex(l => l.Trim().Equals($"[{section}]", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.Add($"[{section}]");
            lines.Add($"{key}={value}");
            return;
        }
        var end = start + 1;
        while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
        for (var i = start + 1; i < end; i++)
        {
            var eq = lines[i].IndexOf('=');
            if (eq > 0 && lines[i][..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { lines[i] = $"{key}={value}"; return; }
        }
        var at = end;
        while (at > start + 1 && lines[at - 1].Trim().Length == 0) at--;
        lines.Insert(at, $"{key}={value}");
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["activeSave"] = "",
        ["ownerName"] = "",
        ["publicIp"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "activeSave", Label = "Active save", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "Save the server loads (ActiveSaveFileDescriptiveName). Empty = keep the current one." },
            new() { Key = "ownerName", Label = "Owner Steam name", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "Your Steam name: the owner gets admin rights on the server." },
            new() { Key = "publicIp", Label = "Public IP", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "The address players connect to. Empty = found automatically at every start." },
        ]);
        return fields;
    }
}
