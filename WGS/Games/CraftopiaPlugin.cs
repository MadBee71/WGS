using System.IO;
using WGS.Models;

namespace WGS.Games;

public class CraftopiaPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "craftopia";
    public override string GameName        => "Craftopia";
    public override string Description     => "Open-world multiplayer survival/crafting sandbox — needs an unusually wide port range opened";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1670340; // dedicated server — different from the game's own appid (1307550)
    public override int    GameStoreAppId  => 1307550;
    public override string Executable      => "Craftopia.exe";
    public override int    DefaultPort      => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 8;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    // ServerSetting.ini next to the program. Its server password is a number of at most 8 digits.
    private static string ConfigPath(GameServer s) => Path.Combine(s.InstallPath, "ServerSetting.ini");

    private static bool IsPin(string? v) => !string.IsNullOrEmpty(v) && v.Length <= 8 && v.All(char.IsAsciiDigit);

    private static string Apply(string text, GameServer s)
    {
        text = ConfigText.Ini(text, "Host", ("port", s.ServerPort.ToString()), ("maxPlayerNumber", s.MaxPlayers.ToString()));
        if (IsPin(s.ServerPassword)) return ConfigText.Ini(text, "Host", ("usePassword", "1"), ("serverPassword", s.ServerPassword));
        return string.IsNullOrEmpty(s.ServerPassword) ? ConfigText.Ini(text, "Host", ("usePassword", "0")) : text;
    }

    public override string? ValidateBeforeStart(GameServer s) =>
        File.Exists(ConfigPath(s) + ".wgs-managed") && !string.IsNullOrEmpty(s.ServerPassword) && !IsPin(s.ServerPassword)
            ? "Craftopia's server password is a number of at most 8 digits. Change the Password field or leave it empty."
            : null;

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
        => $"-batchmode -nographics -port={s.ServerPort}";

    public override Dictionary<string, string> GetDefaultSettings() => new();
    public override List<ConfigField> GetConfigFields() => BaseFields();
}
