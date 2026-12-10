using WGS.Models;

namespace WGS.Games;

public class BarotraumaPlugin : GamePluginBase, IWorkshopPlugin, IA2SQueryPlugin
{
    public override string GameId          => "barotrauma";
    public override string GameName        => "Barotrauma";
    public override string Description     => "Co-op submarine survival horror set beneath the ice of Europa";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 1026340;
    public override int    GameStoreAppId  => 602960;
    public override int    WorkshopAppId   => 602960;

    public string ModTargetDirectory => @"LocalMods";
    public Task OnModDownloadedAsync(string s, string w, ulong id, string n) => GroupBHelper.OnModDownloadedAsync(s, w, id, ModTargetDirectory);
    public Task OnModRemovedAsync(string s, string w, ulong id, string n)    => GroupBHelper.OnModRemovedAsync(s, id, ModTargetDirectory);
    public string BuildModArguments(IReadOnlyList<ulong> ids, string _) => string.Empty;
    public override string Executable      => "DedicatedServer.exe";
    public override int    DefaultPort     => 27015;
    public override int    DefaultQueryPort => 27016;
    public override int    DefaultMaxPlayers => 16;

    protected override bool FilterUnityShaderNoise => true;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    // Name, password, player limit and ports are command-line options of DedicatedServer.exe; the server writes them
    // into serversettings.xml (checked 10.12.2026).
    public override string BuildStartArguments(GameServer s)
    {
        var args = $"-name \"{(string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName).Replace("\"", "'")}\" -port {s.ServerPort} -maxplayers {Math.Max(1, s.MaxPlayers)}";
        if (s.QueryPort > 0 && s.QueryPort != s.ServerPort) args += $" -queryport {s.QueryPort}";
        if (!string.IsNullOrEmpty(s.ServerPassword)) args += $" -password \"{s.ServerPassword.Replace("\"", "")}\"";
        return args;
    }

    public override Dictionary<string, string> GetDefaultSettings() => new();

    public override List<ConfigField> GetConfigFields() => BaseFields();
}
