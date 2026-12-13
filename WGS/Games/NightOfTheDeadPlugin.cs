using System.IO;
using WGS.Models;

namespace WGS.Games;

public class NightOfTheDeadPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "nightofthedead";
    public override string GameName        => "Night of the Dead";
    public override string Description     => "Co-op zombie survival and base building";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1420710;
    public override string Executable      => @"LF\Binaries\Win64\LFServer-Win64-Shipping.exe";
    public override int    DefaultPort      => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 16;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    // StartServer.bat copies the shipped ServerSettings.ini to LF\Saved\Config, where the server reads it. A new
    // installation gets that file from WGS, without the template's placeholder texts and admin password.
    private static string SettingsPath(GameServer s) => Path.Combine(s.InstallPath, "LF", "Saved", "Config", "ServerSettings.ini");

    public override Task OnNewInstallAsync(GameServer s)
    {
        var template = Path.Combine(s.InstallPath, "ServerSettings.ini");
        if (File.Exists(template) && !File.Exists(SettingsPath(s)))
        {
            var text = ConfigText.Ini(File.ReadAllText(template), "SystemSettings",
                ("IngameAdminPassword", ""), ("DefaultMessageOfTheDay", ""), ("SaveName", "WGS"));
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath(s))!);
            File.WriteAllText(SettingsPath(s), text);
            MarkManaged(SettingsPath(s));
        }
        return Task.CompletedTask;
    }

    public override Task PreStartAsync(GameServer s)
    {
        if (File.Exists(SettingsPath(s)))
            WriteManagedConfig(SettingsPath(s), "", t => ConfigText.Ini(t, "ServerSettings",
                ("ServerName", s.ServerName), ("Password", s.ServerPassword ?? ""), ("MaxPlayers", s.MaxPlayers.ToString())));
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s)
        => $"?listen -log -CRASHREPORTS -port={s.ServerPort} -name=\"{s.ServerName}\"";

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
