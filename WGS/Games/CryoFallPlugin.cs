using System.Xml.Linq;
using System.IO;
using WGS.Models;

namespace WGS.Games;

public class CryoFallPlugin : GamePluginBase
{
    public override string GameId          => "cryofall";
    public override string GameName        => "CryoFall";
    public override string Description     => "Top-down sci-fi survival game — runs on .NET, not SteamCMD-installable";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 0; // confirmed: cannot be installed/updated via SteamCMD
    public override string Executable      => "dotnet";
    public override string? GetWorkingDirectory(GameServer server) => Path.Combine(server.InstallPath, "Binaries", "Server");
    public override int    DefaultPort     => 6000;
    public override int    DefaultQueryPort => 6000;
    public override int    DefaultMaxPlayers => 16;

    // Verified working as of this writing (real 478MB payload, HTTP 200) — CryoFall ships
    // infrequent updates, so this version-pinned URL may need a manual bump eventually; there is
    // no version-agnostic "latest" endpoint published.
    public override Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server)
        => Task.FromResult<(string, string)?>(("1.33.1.15", "https://atomictorch.com/Files/CryoFall_Server_v1.33.1.15.zip"));

    // The server completes the file with its own defaults on first start; an existing SettingsServer.xml is left alone.
    public override Task PreStartAsync(GameServer s)
    {
        WriteManagedConfig(Path.Combine(s.InstallPath, "Data", "SettingsServer.xml"), "<settings version=\"20\"><network /><server /></settings>",
            text => ConfigText.Xml(text, root =>
            {
                static XElement Child(XElement parent, string name)
                {
                    var child = parent.Element(name);
                    if (child == null) parent.Add(child = new XElement(name));
                    return child;
                }
                Child(root, "network").SetElementValue("port", s.ServerPort);
                var server = Child(root, "server");
                if (!string.IsNullOrWhiteSpace(s.ServerName)) server.SetElementValue("name", s.ServerName);
                server.SetElementValue("players_max_count", s.MaxPlayers);
            }));
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s) => "CryoFall_Server.dll loadOrNew";

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
