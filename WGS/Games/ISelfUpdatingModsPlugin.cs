using WGS.Models;

namespace WGS.Games;

/// <summary>
/// A game whose dedicated server downloads and updates its own Steam Workshop mods when it starts. WGS only has to
/// notice that the Workshop has a newer version than the installed one and restart the server.
/// </summary>
public interface ISelfUpdatingModsPlugin
{
    /// <summary>Workshop ids the server is set to load and has already downloaded, each with the unix time of the
    /// installed version.</summary>
    Dictionary<ulong, long> GetInstalledWorkshopMods(GameServer server);
}
