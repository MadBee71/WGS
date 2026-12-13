using WGS.Models;

namespace WGS.Games;

public class Automobilista2Plugin : GamePluginBase
{
    public override string GameId          => "ams2";
    public override string GameName        => "Automobilista 2";
    public override string Description     => "⚠ Requires manual server.cfg setup AFTER install (config_sample\\ folder, UserGuide.pdf) — track rotation and admin settings are not configured here";
    public override string Category        => "Racing";
    public override int    SteamAppId      => 1338040;
    public override int    GameStoreAppId  => 1066890;
    public override string Executable      => "DedicatedServerCmd.exe";
    public override int    DefaultPort     => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 26;

    public override string BuildStartArguments(GameServer s) => string.Empty;

    public override Dictionary<string, string> GetDefaultSettings() => new();

    // AMS2's settings live in server.cfg next to the exe; a new one starts from the shipped
    // config_sample\server_game_controlled.cfg. Event and track rotation stay with the owner.
    public override Task PreStartAsync(GameServer s)
    {
        var sample = System.IO.Path.Combine(s.InstallPath, "config_sample", "server_game_controlled.cfg");
        if (System.IO.File.Exists(sample))
            WriteManagedConfig(System.IO.Path.Combine(s.InstallPath, "server.cfg"), System.IO.File.ReadAllText(sample), t => Apply(t, s));
        return Task.CompletedTask;
    }

    internal static string Apply(string text, GameServer s)
    {
        var query = s.QueryPort != s.ServerPort ? s.QueryPort : s.ServerPort + 1;
        foreach (var (key, value) in new[] { ("name", ConfigText.Quoted(s.ServerName)), ("password", ConfigText.Quoted(s.ServerPassword)),
                     ("maxPlayerCount", s.MaxPlayers.ToString()), ("hostPort", s.ServerPort.ToString()), ("queryPort", query.ToString()) })
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^([ \t]*" + key + @"[ \t]*:[ \t]*)[^\r\n]*", m => m.Groups[1].Value + value);
        return text;
    }

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
