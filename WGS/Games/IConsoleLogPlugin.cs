using WGS.Models;

namespace WGS.Games;

/// <summary>
/// For servers that write their console output to their own console window and log file instead of the stdout WGS
/// captures (a window program that allocates a console, e.g. Space Engineers). WGS then shows the newest log file
/// created by the run in its console.
/// </summary>
public interface IConsoleLogPlugin
{
    (string Folder, string Pattern) GetConsoleLog(GameServer server);

    /// <summary>
    /// True when the server must not get redirected standard handles at all. WGS then starts it with a hidden console
    /// of its own, exactly as a normal command window would, and console commands cannot be sent to it.
    /// </summary>
    bool OwnHiddenConsole => false;

    /// <summary>
    /// With <see cref="OwnHiddenConsole"/>: console commands (and the plugin's stop command) are typed into the
    /// server's hidden console, for servers that only read commands from a real console (tModLoader).
    /// </summary>
    bool AcceptsTypedCommands => false;

    /// <summary>
    /// True when the log file is the complete record and what reaches stdout is only a part of it (Icarus: stdout has the
    /// Display-level lines, the file everything the game's own console window used to show). WGS then shows the file and
    /// not stdout, so the console has every line once and in order. Until the file is found, stdout lines are held
    /// back, and they are shown after all if the file never appears.
    /// </summary>
    bool LogFileReplacesStdout => false;

    /// <summary>Whether a file matching the pattern is the log of the run started at <paramref name="startedUtc"/>.</summary>
    bool IsRunLog(System.IO.FileInfo file, DateTime startedUtc) => file.CreationTimeUtc >= startedUtc.AddSeconds(-2);

    /// <summary>Process name used by earlier WGS versions, so a server they left running can still be reattached.</summary>
    string? LegacyProcessName => null;

    /// <summary>The text to show for a log line, or null to hide it.</summary>
    string? FormatLogLine(string line);
}
