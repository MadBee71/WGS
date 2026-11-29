using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using WGS.Models;
using WGS.Services;

namespace WGS.Games;

public class SoulmaskPlugin : GamePluginBase, IA2SQueryPlugin, ILocalConsolePlugin
{
    public override string GameId          => "soulmask";
    public override string GameName        => "Soulmask";
    public override string Description     => "Open-world tribal survival with NPC followers";
    public override string Category        => "Survival";
    public override int    SteamAppId      => 3017310;
    public override int    GameStoreAppId  => 2646460;
    public override string Executable      => @"WS\Binaries\Win64\WSServer-Win64-Shipping.exe";
    public override int    DefaultPort     => 8777;
    public override int    DefaultQueryPort => 27015;
    public override int    DefaultMaxPlayers => 20;


    public string A2SHost => "127.0.0.1";
    public int GetA2SPort(Models.GameServer server) => server.QueryPort > 0 ? server.QueryPort : DefaultQueryPort;
    public override string BuildStartArguments(GameServer s)
    {
        var map       = S(s, "map",       "Level01_Main");
        var mode      = S(s, "gameMode",  "pve");
        var adminPass = S(s, "adminPass", "");
        var pass      = s.ServerPassword ?? "";   // the GUI Password field (not a GameSpecificSettings key)

        var args = $"{map} -server -log -UTF8Output " +
                   $"-Port={s.ServerPort} -QueryPort={s.QueryPort} " +
                   $"-SteamServerName=\"{s.ServerName}\" -MaxPlayers={s.MaxPlayers}" +
                   $" -{mode}";

        if (!string.IsNullOrWhiteSpace(pass))     args += $" -PSW=\"{pass}\"";
        if (!string.IsNullOrWhiteSpace(adminPass)) args += $" -adminpsw=\"{adminPass}\"";

        // The server only takes console commands (including save-and-exit) over its EchoPort, which it opens on
        // 127.0.0.1 only. A -EchoPort in the server's custom arguments wins.
        if (EchoPortFromArgs(s) == null) args += $" -EchoPort={GetEchoPort(s)}";

        return args;
    }

    private static int? EchoPortFromArgs(GameServer s)
    {
        var match = Regex.Match(s.CustomArgs ?? "", @"(?<!\S)-EchoPort=""?(\d{1,5})", RegexOptions.IgnoreCase);
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }

    /// <summary>The port from the custom arguments or the setting, otherwise 18888 moved along with the game port
    /// so that several servers on one PC do not share it.</summary>
    public int GetEchoPort(GameServer s)
    {
        if (EchoPortFromArgs(s) is { } fromArgs) return fromArgs;
        if (int.TryParse(S(s, "echoPort", ""), out var set) && set is > 0 and <= 65535) return set;
        var port = 18888 + (s.ServerPort - DefaultPort);
        return port is > 1023 and <= 65535 ? port : 18888;
    }

    public string ConsoleStopCommand => "SaveAndExit 3";
    public int ConsoleStopTimeoutSeconds => 180;

    public override string? GetBroadcastCommand(string message) => $"say {message}";

    public async Task<(bool Ok, string Response)> SendConsoleCommandAsync(GameServer server, string command)
    {
        command = command.Replace("\r", " ").Replace("\n", " ").Trim();
        var port = GetEchoPort(server);

        // Only talk to a port this server's own process is listening on: another Soulmask server could own it.
        if (server.RunningPid <= 0 || !ProcessNetworkTracker.GetListeningPortsForPid(server.RunningPid).Contains(port))
            return (false, $"The server console (EchoPort {port}) is not available. It opens when the server has finished " +
                           "starting. A server started by an earlier WGS version does not have it until it is restarted.");

        // "help" is shown a page at a time
        string[] lines = command.Equals("help", StringComparison.OrdinalIgnoreCase) ? ["help", "2", "3", "q"] : [command];
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(3));
            var stream = client.GetStream();
            var response = new StringBuilder();
            foreach (var line in lines)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"));
                response.Append(await ReadReplyAsync(stream));
            }
            return (true, response.ToString().Trim());
        }
        catch (Exception ex) when (ex is SocketException or System.IO.IOException or TimeoutException)
        {
            return (false, $"Could not send the command to the server console: {ex.Message}");
        }
    }

    /// <summary>The server runs a command on its next tick, which can be many seconds away while it is busy (just after
    /// start-up, during a save), and drops it if the connection has been closed by then. So the connection is held open
    /// until the reply arrives.</summary>
    private static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(30);

    // The console has no end-of-reply marker: wait for the first text, then until it has been quiet for a moment.
    private static async Task<string> ReadReplyAsync(NetworkStream stream)
    {
        var data = new System.IO.MemoryStream();
        var buffer = new byte[8192];
        var started = DateTime.UtcNow;
        var last = started;
        var hasText = false; // the greeting is only empty lines and does not count
        while (DateTime.UtcNow - started < ReplyWait)
        {
            if (stream.DataAvailable)
            {
                var read = await stream.ReadAsync(buffer);
                if (read <= 0) break;
                data.Write(buffer, 0, read);
                hasText |= buffer.AsSpan(0, read).IndexOfAnyExcept((byte)'\r', (byte)'\n', (byte)' ') >= 0;
                last = DateTime.UtcNow;
                continue;
            }
            if (hasText && DateTime.UtcNow - last > TimeSpan.FromSeconds(1)) break;
            await Task.Delay(50);
        }
        return Encoding.UTF8.GetString(data.ToArray());
    }

    public override Dictionary<string, string> GetDefaultSettings() => new()
    {
        ["map"]       = "Level01_Main",
        ["gameMode"]  = "pve",
        ["adminPass"] = "",
        ["echoPort"]  = "",
    };

    public override List<ConfigField> GetConfigFields()
    {
        var fields = BaseFields();
        fields.AddRange([
            new() { Key = "map",       Label = "Map",            FieldType = ConfigFieldType.Dropdown, DefaultValue = "Level01_Main",
                    Options = ["Level01_Main", "DLC_Level01_Main"],
                    Description = "Level01_Main = base game. DLC_Level01_Main = Civilizations DLC (requires owning the DLC)." },
            new() { Key = "gameMode",  Label = "Game mode",      FieldType = ConfigFieldType.Dropdown, DefaultValue = "pve", Options = ["pve", "pvp"] },
            new() { Key = "adminPass", Label = "Admin password",  FieldType = ConfigFieldType.Password, DefaultValue = "" },
            new() { Key = "echoPort",  Label = "Console port (EchoPort)", FieldType = ConfigFieldType.Text, DefaultValue = "",
                    Description = "Local port WGS uses to send commands and to save and stop the server. Leave empty for automatic (18888 with game port 8777)." },
        ]);
        return fields;
    }
}
