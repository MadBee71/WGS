using WGS.Models;

namespace WGS.Games;

/// <summary>
/// Games whose world rules are chosen in the game client and travel inside the world's save file: the owner makes
/// the world in the game and WGS copies that file to the server.
/// </summary>
public interface IWorldImportPlugin
{
    /// <summary>Shown above the button.</summary>
    string WorldImportHelp { get; }
    /// <summary>File dialog filter.</summary>
    string WorldImportFilter { get; }
    /// <summary>Where the game client keeps its saves on this PC (may not exist).</summary>
    string ClientSaveDirectory { get; }
    /// <summary>Makes the file the server's world. Returns what was done; throws when the file cannot be used.</summary>
    string ImportWorld(GameServer server, string sourceFile);
}
