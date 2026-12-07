using System.IO;
using WGS.Models;

namespace WGS.Games;

public class FiveMEnhancedPlugin : GamePluginBase
{
    public override string GameId            => "fivem_enhanced";
    public override string GameName          => "Grand Theft Auto V Enhanced (FiveM)";
    public override string Description       => "FiveM for GTAV Enhanced — uses cfx-server.exe (early access). Server artifacts downloaded from Cfx.re.";
    public override string Category          => "Open World";
    public override int    SteamAppId        => 0;
    public override int    GameStoreAppId    => 271590;
    public override string Executable        => "cfx-server.exe";
    public override int    DefaultPort       => 30120;
    public override int    DefaultQueryPort  => 30120;
    public override int    DefaultMaxPlayers => 32;
    public override bool   HasRcon           => true;
    public override bool   SupportsVersionCheck => true;
    public override string EngineFamily      => "fivem";

    public override async Task<(string Build, string Url)?> GetManualDownloadInfoAsync(GameServer server)
    {
        var info = await CfxEnhancedArtifactHelper.GetLatestAsync();
        return info == null ? null : (info.Build, info.DownloadUrl);
    }

    public override async Task<string?> CheckForUpdateAsync(GameServer server)
    {
        var installed = S(server, "installedBuild", "");
        var info = await GetManualDownloadInfoAsync(server);
        return info != null && info.Value.Build != installed ? info.Value.Build : null;
    }

    public override async Task<(string? Recommended, string? Latest)> GetAvailableBuildsAsync(GameServer server)
    {
        var recommended = await CfxEnhancedArtifactHelper.GetRecommendedAsync();
        var latest      = await CfxEnhancedArtifactHelper.GetLatestAsync();
        return (recommended?.Build, latest?.Build);
    }

    public override Task PreStartAsync(GameServer s) => Task.CompletedTask;

    public override string? GetStopCommand(GameServer server) => "quit";

    public override string BuildStartArguments(GameServer s) => string.Empty;

    // txAdmin requires an absolute data path. Empty (the default) or the old broken "....txData" placeholder
    // means "use <install folder>\txData"; a relative path is resolved against the install folder.
    private static string TxDataPath(GameServer s)
    {
        var v = (s.GameSpecificSettings.TryGetValue("TXHOST_DATA_PATH", out var raw) ? raw : "")?.Trim() ?? "";
        if (v.Length == 0 || v == "....txData") return Path.Combine(s.InstallPath, "txData");
        return Path.IsPathRooted(v) ? v : Path.GetFullPath(Path.Combine(s.InstallPath, v));
    }

    public override Dictionary<string, string> GetProcessEnvironmentVariables(GameServer s) => new()
    {
        ["TXHOST_DATA_PATH"] = TxDataPath(s),
        ["TXHOST_TXA_PORT"]  = S(s, "TXHOST_TXA_PORT",  "40120"),
    };

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["TXHOST_DATA_PATH"] = "",
        ["TXHOST_TXA_PORT"]  = "40120",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "TXHOST_DATA_PATH", Label = "TxAdmin Data Path", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "TxAdmin server data path (TXHOST_DATA_PATH). CFX license key and all other settings are configured inside txAdmin after first launch." },
            new() { Key = "TXHOST_TXA_PORT",  Label = "TxAdmin Port",      FieldType = ConfigFieldType.Text, DefaultValue = "40120",
                    Description = "Port txAdmin listens on. Default is 40120." },
        ]);
        return fields;
    }
}
