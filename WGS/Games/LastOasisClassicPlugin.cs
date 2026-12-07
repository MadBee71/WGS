using WGS.Models;

namespace WGS.Games;

public class LastOasisClassicPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "lastoasisclassic";
    public override string GameName        => "Last Oasis Classic";
    public override string Description     => "⚠ Support ended — does not work. " + Ended;
    // The classic branch was last updated in 2022 and its backend (classic-backend.last-oasis.com) answers 503,
    // so the server cannot register.
    private const string Ended = "The Last Oasis Classic server can no longer register: its backend is down and the classic branch has not been updated since 2022. Use the Last Oasis server instead.";
    public override string? SupportEndedNote => Ended;
    public override string Category        => "Survival";
    public override int    SteamAppId      => 920720;
    public override string SteamBranch     => "classic";
    public override string Executable      => @"Mist\Binaries\Win64\MistServer-Win64-Shipping.exe";
    public override int    DefaultPort      => 5555;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 100;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s) => LastOasisPlugin.BuildArgs(s, "-nouPnP ", "");
    public override string? ValidateBeforeStart(GameServer s) => LastOasisPlugin.ValidateKeys(s);

    public override Dictionary<string, string> GetDefaultSettings() => LastOasisPlugin.DefaultSettings();
    public override List<ConfigField> GetConfigFields() => LastOasisPlugin.Fields(BaseFields());
}
