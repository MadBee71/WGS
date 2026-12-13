using System.IO;
using WGS.Models;

namespace WGS.Games;

public class UrbanTerrorPlugin : GamePluginBase
{
    public override string GameId          => "urbanterror";
    public override string Description     => "⚠ Manual install required — download and install it yourself, then point this server at that folder — free tactical FPS built on the idTech3 engine";
    public override string GameName        => "Urban Terror";
    public override string Category        => "FPS";
    public override int    SteamAppId      => 0;
    // Not on Steam — urbanterror.info's download page routes every link (including nonexistent
    // paths) through an obfuscated redirector that always returns 200 OK, so no download URL
    // could be verified reliably. Manual install: get it from urbanterror.info/downloads yourself.
    // The official 4.3.4 package names its dedicated server Quake3-UrT-Ded.exe; ioUrTded.exe is kept for folders that have that one.
    public override string Executable      => "Quake3-UrT-Ded.exe";
    public override string GetExecutable(GameServer server)
        => !File.Exists(Path.Combine(server.InstallPath, Executable)) && File.Exists(Path.Combine(server.InstallPath, "ioUrTded.exe"))
            ? "ioUrTded.exe" : Executable;
    public override int    DefaultPort     => 27960;
    public override int    DefaultQueryPort => 27960;
    public override int    DefaultMaxPlayers => 16;

    public override Task PreStartAsync(GameServer s)
    {
        WriteManagedConfig(Path.Combine(s.InstallPath, "q3ut4", "server.cfg"), "", text =>
        {
            text = ConfigText.Line(text, "seta sv_hostname", "seta sv_hostname " + ConfigText.Quoted(string.IsNullOrWhiteSpace(s.ServerName) ? "WGS Urban Terror Server" : s.ServerName));
            text = ConfigText.Line(text, "seta sv_maxclients", "seta sv_maxclients " + s.MaxPlayers);
            text = ConfigText.Line(text, "seta g_password", "seta g_password " + ConfigText.Quoted(s.ServerPassword));
            return ConfigText.Line(text, "seta net_port", "seta net_port " + s.ServerPort);
        });
        return Task.CompletedTask;
    }

    // The port must be given with "+set" (read before the network starts), and without "+map" no game is opened.
    public override string BuildStartArguments(GameServer s)
    {
        var map = S(s, "map", "ut4_turnpike").Trim();
        if (map.Length == 0 || !map.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) map = "ut4_turnpike";
        // A server.cfg with its own "map" line decides the map itself.
        var cfg = Path.Combine(s.InstallPath, "q3ut4", "server.cfg");
        var cfgHasMap = File.Exists(cfg) && File.ReadLines(cfg).Any(l => l.TrimStart().StartsWith("map ", StringComparison.OrdinalIgnoreCase));
        return $"+set dedicated 2 +set net_port {s.ServerPort} +exec server.cfg" + (cfgHasMap ? "" : $" +map {map}");
    }

    public override Dictionary<string, string> GetDefaultSettings() => new() { ["map"] = "ut4_turnpike" };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.Add(new() { Key = "map", Label = "Map", FieldType = ConfigFieldType.Text, DefaultValue = "ut4_turnpike" });
        return fields;
    }
}
