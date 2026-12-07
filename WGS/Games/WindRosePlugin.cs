using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WGS.Models;

namespace WGS.Games;

/// <summary>
/// Windrose dedicated server. The server has no documented launch arguments for its settings: name, password,
/// player count, invite code and connection mode live in R5\ServerDescription.json, which the server creates on its
/// first start (official Dedicated Server Guide, game version 0.10). WGS writes its settings into that file before
/// every start and leaves every other field (PersistentServerId, WorldIslandId, ...) as the server wrote it.
/// </summary>
public class WindRosePlugin : GamePluginBase
{
    public override string GameId          => "windrose";
    public override string GameName        => "Windrose";
    public override string Description     => "Sail, explore and survive in an open-world ocean";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 4129620;
    public override int    GameStoreAppId  => 3041230;
    public override string Executable      => @"R5\Binaries\Win64\WindroseServer-Win64-Shipping.exe";
    // Only used for Direct IP connections (DirectConnectionServerPort, TCP and UDP). With invite codes the
    // server connects out through NAT punch-through and needs no open port. Windrose has no query port.
    public override int    DefaultPort     => 7777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 4;

    // On Ctrl+C the server saves ("synchronous save backup requested ... RocksDB instance closed ... Game engine
    // shut down") before it exits - seen in the R5.log of build 0.10.0.9.32 by the WindowsGSM WorldGuard plugin
    // (MIT, BARCELOSTV). Without it Stop could only kill the process. Windows reports exit code 0xC0000005 even
    // after that clean shutdown.
    public override bool UseCtrlCStop => true;

    public static string DescriptionFile(GameServer s) => Path.Combine(s.InstallPath, "R5", "ServerDescription.json");
    public static string SaveProfilesDir(GameServer s) => Path.Combine(s.InstallPath, "R5", "Saved", "SaveProfiles");

    public override string BuildStartArguments(GameServer s)
    {
        var extra = S(s, "extraArgs");
        return "-log" + (string.IsNullOrWhiteSpace(extra) ? "" : " " + extra);
    }

    private static readonly Regex InviteCodeRx = new("^[0-9A-Za-z]{6,}$", RegexOptions.Compiled);

    /// <summary>A world exists but ServerDescription.json is gone: the server would start a new, empty world and the
    /// old one would no longer be used. Stop here instead and say how to get it back.</summary>
    public override string? ValidateBeforeStart(GameServer s)
    {
        var invite = S(s, "inviteCode").Trim();
        if (invite.Length > 0 && !InviteCodeRx.IsMatch(invite))
            return "Windrose invite code: use at least 6 characters, letters A-Z, a-z and digits 0-9 only (it is case-sensitive). Leave it empty to keep the code the server made.";

        if (!File.Exists(DescriptionFile(s)) && HasWorld(s))
            return "Windrose: R5\\ServerDescription.json is missing, but this server has a world. Without the file the server " +
                   "would start a new world. Restore a backup (WGS backups include the file) or copy the file back, then start again.";
        return null;
    }

    private static bool HasWorld(GameServer s)
    {
        try
        {
            var profiles = SaveProfilesDir(s);
            if (!Directory.Exists(profiles)) return false;
            return Directory.EnumerateDirectories(profiles, "Worlds", SearchOption.AllDirectories)
                .Any(w => Directory.EnumerateDirectories(w).Any());
        }
        catch { return false; }
    }

    public override async Task PreStartAsync(GameServer s)
    {
        var path = DescriptionFile(s);
        // First start: the server writes the file itself (with a new world and invite code). WGS's settings are
        // written on the next start.
        if (!File.Exists(path)) return;

        var raw = await File.ReadAllBytesAsync(path);
        var bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        JObject root;
        try { root = JObject.Parse(Encoding.UTF8.GetString(raw).TrimStart('﻿')); }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Windrose: R5\\ServerDescription.json is not valid JSON, so WGS did not start the server " +
                                                "(the server could replace it with a new world). Fix or restore the file. " + ex.Message);
        }
        if (root["ServerDescription_Persistent"] is not JObject p)
            throw new InvalidOperationException("Windrose: R5\\ServerDescription.json has no ServerDescription_Persistent section. Restore the file from a backup.");

        var name = string.IsNullOrWhiteSpace(s.ServerName) ? s.DisplayName : s.ServerName;
        if (!string.IsNullOrWhiteSpace(name)) p["ServerName"] = name;

        var password = s.ServerPassword ?? "";
        p["Password"] = password;
        p["IsPasswordProtected"] = password.Length > 0;

        if (s.MaxPlayers > 0) p["MaxPlayerCount"] = s.MaxPlayers;

        var direct = S(s, "connection", "Invite code") == "Direct IP";
        p["UseDirectConnection"] = direct;
        if (s.ServerPort is > 0 and < 65536) p["DirectConnectionServerPort"] = s.ServerPort;

        var region = S(s, "region", "Automatic");
        p["UserSelectedRegion"] = region is "EU" or "SEA" or "CIS" ? region : "";

        // Invite code: the user's own code, or keep the server's and show it in the settings.
        var invite = S(s, "inviteCode").Trim();
        if (InviteCodeRx.IsMatch(invite)) p["InviteCode"] = invite;
        else if (p["InviteCode"]?.Type == JTokenType.String && !string.IsNullOrEmpty((string?)p["InviteCode"]))
            s.GameSpecificSettings["inviteCode"] = (string)p["InviteCode"]!;

        var json = root.ToString(Formatting.Indented);
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bom) bytes = [0xEF, 0xBB, 0xBF, .. bytes];
        var tmp = path + ".wgs.tmp";
        await File.WriteAllBytesAsync(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["connection"] = "Invite code",
        ["inviteCode"] = "",
        ["region"]     = "Automatic",
        ["extraArgs"]  = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.Add(new()
        {
            Key = "connection", Label = "How players connect", FieldType = ConfigFieldType.Dropdown, DefaultValue = "Invite code",
            Options = ["Invite code", "Direct IP"],
            Description = "Invite code: players join with the code, no ports to open. Direct IP: players join with IP:port and the " +
                          "server port must be open for TCP and UDP. One or the other - a Direct IP server is not found by its invite code.",
        });
        fields.Add(new()
        {
            Key = "inviteCode", Label = "Invite code", FieldType = ConfigFieldType.Text, DefaultValue = "",
            Description = "Shown here after the server has made one. You can set your own: at least 6 letters (A-Z, a-z) and digits, case-sensitive.",
        });
        fields.Add(new()
        {
            Key = "region", Label = "Connection region", FieldType = ConfigFieldType.Dropdown, DefaultValue = "Automatic",
            Options = ["Automatic", "EU", "SEA", "CIS"],
            Description = "Invite code connections. EU also covers North America. All players should use the same region.",
        });
        fields.Add(new() { Key = "extraArgs", Label = "Extra arguments", FieldType = ConfigFieldType.Text, DefaultValue = "" });
        return fields;
    }
}
