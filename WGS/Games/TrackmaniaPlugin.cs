using System.Xml.Linq;
using System.IO;
using WGS.Models;

namespace WGS.Games;

public class TrackmaniaPlugin : GamePluginBase
{
    public override string GameId          => "trackmania";
    public override string GameName        => "Trackmania";
    public override string Description     => "⚠ Requires a free Nadeo dedicated-server account BEFORE starting (Settings, create at trackmania.com — not a regular Ubisoft account) — stunt racing with a dedicated server";
    public override string Category        => "Racing";
    public override int    SteamAppId      => 0;
    // TrackmaniaServer.exe is downloaded manually from Trackmania's own dedicated-server page, and
    // login uses a dedicated-server account (created at trackmania.com, NOT a normal player
    // account) whose credentials go into dedicated_cfg.txt — nothing here can be automated by WGS.
    public override string Executable      => "TrackmaniaServer.exe";
    public override int    DefaultPort     => 2350;
    public override int    DefaultQueryPort => 5000;
    public override int    DefaultMaxPlayers => 32;

    public override Task PreStartAsync(GameServer s)
    {
        WriteManagedConfig(Path.Combine(s.InstallPath, "UserData", "Config", "dedicated_cfg.txt"), "<dedicated></dedicated>",
            text => ApplyDedicatedConfig(text, s));
        WriteConfigIfMissing(Path.Combine(s.InstallPath, "UserData", "Maps", "MatchSettings", "tracklist.txt"), "");
        return Task.CompletedTask;
    }

    private string ApplyDedicatedConfig(string text, GameServer s) => ConfigText.Xml(text, root =>
    {
        static XElement Child(XElement parent, string name)
        {
            var child = parent.Element(name);
            if (child == null) parent.Add(child = new XElement(name));
            return child;
        }
        var pass = S(s, "nadeoPassword", "");

        var levels = Child(root, "authorization_levels");
        var admin = levels.Elements("level").FirstOrDefault(l => (string?)l.Element("name") == "SuperAdmin");
        if (admin == null) levels.Add(admin = new XElement("level", new XElement("name", "SuperAdmin")));
        admin.SetElementValue("password", pass);

        var account = Child(root, "masterserver_account");
        account.SetElementValue("login", S(s, "nadeoLogin", ""));
        account.SetElementValue("password", pass);

        var options = Child(root, "server_options");
        options.SetElementValue("name", string.IsNullOrWhiteSpace(s.ServerName) ? "WGS Trackmania Server" : s.ServerName);
        options.SetElementValue("password", s.ServerPassword ?? "");
        options.SetElementValue("max_players", s.MaxPlayers);
    });

    public override string? ValidateBeforeStart(GameServer server)
        => string.IsNullOrWhiteSpace(S(server, "nadeoLogin", ""))
            ? "Trackmania needs a free dedicated-server account (not a regular Ubisoft account) — create one at trackmania.com and enter its login in Settings."
            : null;

    public override string BuildStartArguments(GameServer s)
        => $"/title=Trackmania /game_settings=MatchSettings/tracklist.txt /dedicated_cfg=dedicated_cfg.txt /port={s.ServerPort} /xmlrpc_port={s.QueryPort}";

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["nadeoLogin"]    = "",
        ["nadeoPassword"] = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "nadeoLogin", Label = "Dedicated server login", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "From a dedicated-server account created at trackmania.com — not your normal player login." },
            new() { Key = "nadeoPassword", Label = "Dedicated server password", FieldType = ConfigFieldType.Password, DefaultValue = "" },
        ]);
        return fields;
    }
}
