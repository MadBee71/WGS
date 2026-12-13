using System.IO;
using WGS.Models;

namespace WGS.Games;

public class VintageStoryPlugin : GamePluginBase
{
    public override string GameId          => "vintagestory";
    public override string GameName        => "Vintage Story";
    public override string Description     => "⚠ Manual install required — download needs a Vintagestory.net account login, WGS can't automate it — deep, realistic survival sandbox with strong dedicated server support";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 0;
    // The dedicated server package requires a Vintagestory.net account login to download — WGS
    // cannot automate that, so this is a manual install: the user downloads it themselves once,
    // then points this server at that path.
    public override string Executable      => "VintagestoryServer.exe";
    public override int    DefaultPort     => 42420;
    public override int    DefaultQueryPort => 42420;
    public override int    DefaultMaxPlayers => 16;

    public override Task PreStartAsync(GameServer s)
    {
        WriteManagedConfig(Path.Combine(s.InstallPath, "serverconfig.json"), """{ "AdvertiseServer": true }""",
            text => ConfigText.Json(text, json =>
            {
                json["ServerName"] = string.IsNullOrWhiteSpace(s.ServerName) ? "WGS Vintage Story Server" : s.ServerName;
                json["Port"]       = s.ServerPort;
                json["MaxClients"] = s.MaxPlayers;
                json["Password"]   = s.ServerPassword ?? "";
            }));
        return Task.CompletedTask;
    }

    public override string BuildStartArguments(GameServer s) => "--dataPath \".\"";

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
