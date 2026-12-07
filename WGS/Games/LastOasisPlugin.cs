using WGS.Models;

namespace WGS.Games;

public class LastOasisPlugin : GamePluginBase, IA2SQueryPlugin
{
    public override string GameId          => "lastoasis";
    public override string GameName        => "Last Oasis";
    public override string Description     => "Nomadic survival MMO on walking mobile bases. Needs the Customer Key and a Provider Key from your realm at myrealm.lastoasis.gg";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 920720;
    public override string Executable      => @"Mist\Binaries\Win64\MistServer-Win64-Shipping.exe";
    public override int    DefaultPort      => 5555;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 100;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;

    // Every Last Oasis server is an oasis in a realm: the server stops at once with "ProviderKey parameter must be
    // set." unless it gets the realm's keys from MyRealm.
    // Without -backendapiurloverride the server registers with classic-backend.last-oasis.com, which answers 503.
    public override string BuildStartArguments(GameServer s) => BuildArgs(s, "", "backend-production.last-oasis.com");

    internal static string BuildArgs(GameServer s, string extra, string defaultBackend)
    {
        var args = $"-log -force_steamclient_link -messaging -NoLiveServer -EnableCheats {extra}" +
                   $"-identifier={Identifier(s)} -port={s.ServerPort} " +
                   $"-CustomerKey={Setting(s, "customerKey")} -ProviderKey={Setting(s, "providerKey")} " +
                   $"-slots={s.MaxPlayers} -QueryPort={s.QueryPort}";
        var backend = Setting(s, "backendUrl");
        if (backend.Length == 0) backend = defaultBackend;
        if (backend.Length > 0) args += $" -backendapiurloverride=\"{backend}\"";
        var address = Setting(s, "connectionAddress");
        if (address.Length > 0) args += $" -OverrideConnectionAddress={address}";
        return args;
    }

    // The name the server registers with in the realm; it has to differ between servers of the same realm.
    internal static string Identifier(GameServer s)
    {
        var id = Setting(s, "identifier");
        if (id.Length == 0) id = "wgs-" + s.Id.Replace("-", "")[..8];
        return new string(id.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
    }

    private static string Setting(GameServer s, string key)
        => s.GameSpecificSettings != null && s.GameSpecificSettings.TryGetValue(key, out var v) && v != null ? v.Trim().Replace("\"", "").Replace(" ", "") : "";

    public override string? ValidateBeforeStart(GameServer s) => ValidateKeys(s);

    internal static string? ValidateKeys(GameServer s)
    {
        if (Setting(s, "customerKey").Length == 0 || Setting(s, "providerKey").Length == 0)
            return "Last Oasis servers only run as part of a realm. Sign in at myrealm.lastoasis.gg with Steam, " +
                   "open Hosting > Providers, copy the Customer Key and add a Provider Key, and put both in this server's settings.";
        return null;
    }

    public override Dictionary<string, string> GetDefaultSettings() => DefaultSettings();
    public override List<ConfigField> GetConfigFields() => Fields(BaseFields());

    internal static Dictionary<string, string> DefaultSettings() => new()
    {
        ["customerKey"] = "",
        ["providerKey"] = "",
        ["identifier"] = "",
        ["backendUrl"] = "",
        ["connectionAddress"] = "",
    };

    internal static List<ConfigField> Fields(List<ConfigField> fields)
    {
        fields.AddRange([
            new() { Key = "customerKey", Label = "Customer Key", FieldType = ConfigFieldType.Password, DefaultValue = "",
                    Description = "From myrealm.lastoasis.gg (Hosting > Providers). The same for every server of your realm." },
            new() { Key = "providerKey", Label = "Provider Key", FieldType = ConfigFieldType.Password, DefaultValue = "",
                    Description = "Made at myrealm.lastoasis.gg (Hosting > Providers > Add key)." },
            new() { Key = "identifier", Label = "Server identifier", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "Name the server registers with in your realm; must differ between your servers. Empty = made from the server's id." },
            new() { Key = "backendUrl", Label = "Backend address", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "Leave empty unless the Last Oasis self-hosting guide gives a different backend address." },
            new() { Key = "connectionAddress", Label = "Public address", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "Optional: the public IP players connect to, if the server cannot work it out itself." },
        ]);
        return fields;
    }
}
