using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using WGS.Games;
using WGS.Models;

namespace WGS.Services;

/// <summary>"Also keep mods up to date": finds newer versions of a server's mods and installs them while the server is
/// stopped. Games whose server downloads its own mods (<see cref="ISelfUpdatingModsPlugin"/>) only need the restart.</summary>
public static class ModAutoUpdate
{
    private const string WorkshopDetailsUrl = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly ThunderstoreService Thunderstore = new();
    // Mod versions a restart has already been made for. A version that fails to install is still "newer" at the next
    // check, and must not restart the server again every time.
    private static readonly ConcurrentDictionary<(string Server, string Mod, string Version), bool> Tried = new();

    public sealed record Pending(string Mod, string Version, string Description);

    public static bool IsSupported(IGamePlugin? plugin) => plugin is IThunderstorePlugin or ISelfUpdatingModsPlugin;

    /// <summary>Mods with a newer version that no restart has been made for yet. Throws when it cannot be checked.</summary>
    public static async Task<List<Pending>> CheckAsync(GameServer server)
    {
        var newer = GameRegistry.Get(server.GameId) switch
        {
            IThunderstorePlugin => await CheckThunderstoreAsync(server),
            ISelfUpdatingModsPlugin plugin => await CheckWorkshopAsync(server, plugin),
            _ => [],
        };
        return newer.Where(m => !Tried.ContainsKey((server.Id, m.Mod, m.Version))).ToList();
    }

    public static void MarkTried(GameServer server, IEnumerable<Pending> mods)
    {
        foreach (var m in mods) Tried[(server.Id, m.Mod, m.Version)] = true;
    }

    public static string Describe(IReadOnlyList<Pending> mods)
        => string.Join(", ", mods.Take(5).Select(m => m.Description)) + (mods.Count > 5 ? $" and {mods.Count - 5} more" : "");

    /// <summary>Installs newer mod versions. The server must be stopped. Does nothing for games that download their own
    /// mods, which happens when they start.</summary>
    public static async Task ApplyAsync(GameServer server, Action<string> log)
    {
        if (GameRegistry.Get(server.GameId) is not IThunderstorePlugin plugin) return;
        if (Thunderstore.GetInstalled(server).Count == 0) return;
        log("[Mods] Checking mods for updates...");
        foreach (var line in await Thunderstore.UpdateAllAsync(server, plugin.Thunderstore))
            log($"[Mods] {line}");
    }

    private static async Task<List<Pending>> CheckThunderstoreAsync(GameServer server)
    {
        if (ThunderstoreService.IsBusy(server.InstallPath)) return [];
        return (await Thunderstore.CheckUpdatesAsync(server))
            .Where(m => (m.Enabled || m.IsLoader) && m.HasUpdate)
            .Select(m => new Pending(m.Id, m.LatestVersion!, $"{m.Id} {m.Version} → {m.LatestVersion}"))
            .ToList();
    }

    private static async Task<List<Pending>> CheckWorkshopAsync(GameServer server, ISelfUpdatingModsPlugin plugin)
    {
        var installed = plugin.GetInstalledWorkshopMods(server);
        var newer = new List<Pending>();
        foreach (var ids in installed.Keys.Chunk(100))
        {
            var form = new List<KeyValuePair<string, string>> { new("itemcount", ids.Length.ToString()) };
            for (var i = 0; i < ids.Length; i++)
                form.Add(new($"publishedfileids[{i}]", ids[i].ToString()));

            using var response = await Http.PostAsync(WorkshopDetailsUrl, new FormUrlEncodedContent(form));
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            foreach (var item in doc.RootElement.GetProperty("response").GetProperty("publishedfiledetails").EnumerateArray())
            {
                // result 1 = OK; removed or hidden items have no usable update time.
                if (!item.TryGetProperty("result", out var result) || result.GetInt32() != 1) continue;
                if (!item.TryGetProperty("publishedfileid", out var idText) || !ulong.TryParse(idText.GetString(), out var id)) continue;
                if (!item.TryGetProperty("time_updated", out var time) || !installed.TryGetValue(id, out var have)) continue;
                var latest = time.GetInt64();
                if (latest <= have) continue;
                var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
                newer.Add(new Pending(id.ToString(), latest.ToString(),
                    string.IsNullOrWhiteSpace(title) ? $"Workshop item {id}" : $"{title} (Workshop {id})"));
            }
        }
        return newer;
    }
}
