using System.Collections.Concurrent;
using WGS.Games;
using WGS.Models;

namespace WGS.Services;

/// <summary>
/// Stops the periodic auto-update from looping. When an update "finishes" but the installed build is still not the one
/// Steam offers (files locked, an update that needs a second pass, a different manifest...), the next check would see the
/// same difference, stop the server and update again, forever. The build Steam offered is remembered here and not tried
/// again until Steam offers a different one (or the user updates/validates by hand).
/// </summary>
public static class UpdateGuard
{
    private static readonly ConcurrentDictionary<string, string> _failed = new();

    public static bool IsBlocked(string serverId, string? latest)
        => latest != null && _failed.TryGetValue(serverId, out var b) && b == latest;

    public static void MarkFailed(string serverId, string latest) => _failed[serverId] = latest;

    public static void Clear(string serverId) => _failed.TryRemove(serverId, out _);

    /// <summary>True when the installed build is now <paramref name="latest"/>.</summary>
    public static bool Reached(IGamePlugin plugin, GameServer server, string latest)
        => plugin.GetSteamInstalledBuildId(server) == latest;
}
