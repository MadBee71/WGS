using WGS.Models;

namespace WGS.Games;

/// <summary>
/// For servers that take console commands, including a save-and-exit command, over a local port of their own
/// instead of stdin or RCON. WGS uses it for the console tab, in-game messages and Stop.
/// </summary>
public interface ILocalConsolePlugin
{
    /// <summary>Sends one command. When Ok is false the command was not delivered and Response says why.</summary>
    Task<(bool Ok, string Response)> SendConsoleCommandAsync(GameServer server, string command);

    /// <summary>The command that makes the server save and exit.</summary>
    string ConsoleStopCommand { get; }

    /// <summary>How long Stop waits for the server to save and exit before killing it.</summary>
    int ConsoleStopTimeoutSeconds { get; }
}
