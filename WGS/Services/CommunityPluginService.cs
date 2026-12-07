using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using WGS.Games;

namespace WGS.Services;

/// <summary>One plugin on the owner-approved community list (community-plugins.json on the WGS website).</summary>
public sealed class CommunityPluginEntry
{
    public string Id            { get; set; } = "";
    public string Name          { get; set; } = "";
    public string Game          { get; set; } = "";
    public string Author        { get; set; } = "";
    public string Version       { get; set; } = "";
    public string Description   { get; set; } = "";
    /// <summary>File name on the website, next to the list (the site has no sub-folders).</summary>
    public string File          { get; set; } = "";
    public string Sha256        { get; set; } = "";
    /// <summary>Oldest WGS version the plugin works with ("1.5.51"); empty = any.</summary>
    public string MinWgsVersion { get; set; } = "";
}

public sealed class CommunityPluginList
{
    public List<CommunityPluginEntry> Plugins { get; set; } = [];
}

/// <summary>A community plugin installed on this computer (WGS_Data\plugins\community.json).</summary>
public sealed class InstalledCommunityPlugin
{
    public string Id      { get; set; } = "";
    public string Version { get; set; } = "";
    public string Sha256  { get; set; } = "";
    public string GameId  { get; set; } = "";
}

/// <summary>
/// Community plugins: game plugins made by WGS users, listed only after the WGS owner has checked them. The list and
/// the files come from the WGS website; every file is checked against the SHA-256 on the list before it is used.
/// Installed plugins (and plugins imported from a file) are kept in WGS_Data\plugins and loaded when WGS starts.
/// </summary>
public sealed class CommunityPluginService
{
    public const string DefaultBaseUrl = "https://wgsserver.com/";
    public const string ListFile = "community-plugins.json";
    private const int MaxPluginBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private static readonly Regex SafeFile = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,80}\.cs$");
    private static readonly Regex SafeId   = new(@"^[a-z0-9][a-z0-9_-]{0,40}$");
    private static readonly Regex Hex64    = new(@"^[0-9a-fA-F]{64}$");

    private readonly string _folder;
    private readonly string _baseUrl;
    private readonly HttpClient _http;

    public CommunityPluginService(string pluginsFolder, string? baseUrl = null, HttpClient? http = null)
    {
        _folder  = pluginsFolder;
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/') + "/";
        _http    = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        if (http == null) _http.DefaultRequestHeaders.UserAgent.ParseAdd($"WGS/{UpdateCheckerService.GetCurrentVersion()}");
    }

    public static string FolderFor(string dataFolder) => Path.Combine(dataFolder, "plugins");

    private string InstalledFile => Path.Combine(_folder, "community.json");

    // ── list ─────────────────────────────────────────────────────────────────

    public async Task<List<CommunityPluginEntry>> GetListAsync()
    {
        using var resp = await _http.GetAsync(_baseUrl + ListFile + "?t=" + DateTime.UtcNow.Ticks);
        var text = (await resp.Content.ReadAsStringAsync()).TrimStart('﻿', ' ', '\r', '\n', '\t');
        // A missing file comes back as a 404 or as one of the site's own pages (HTML), never as the list.
        if (!resp.IsSuccessStatusCode || !text.StartsWith('{'))
            throw new InvalidOperationException("the website did not return the list right now — try again later.");
        List<CommunityPluginEntry> list;
        try { list = JsonSerializer.Deserialize<CommunityPluginList>(text, Json)?.Plugins ?? []; }
        catch (JsonException) { throw new InvalidOperationException("the list on the website is not readable — try again later."); }
        // Entries that don't follow the rules are left out rather than trusted.
        return list.Where(e => SafeId.IsMatch(e.Id) && SafeFile.IsMatch(e.File) && Hex64.IsMatch(e.Sha256)
                               && !string.IsNullOrWhiteSpace(e.Name)).ToList();
    }

    public List<InstalledCommunityPlugin> Installed()
    {
        try
        {
            return System.IO.File.Exists(InstalledFile)
                ? JsonSerializer.Deserialize<List<InstalledCommunityPlugin>>(System.IO.File.ReadAllText(InstalledFile), Json) ?? []
                : [];
        }
        catch { return []; }
    }

    private void SaveInstalled(List<InstalledCommunityPlugin> list)
    {
        Directory.CreateDirectory(_folder);
        var tmp = InstalledFile + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(list, Json));
        System.IO.File.Move(tmp, InstalledFile, overwrite: true);
    }

    /// <summary>Null when this WGS is new enough, otherwise why not.</summary>
    public static string? TooOld(CommunityPluginEntry e)
    {
        if (string.IsNullOrWhiteSpace(e.MinWgsVersion) || !Version.TryParse(e.MinWgsVersion, out var need)) return null;
        return Version.TryParse(UpdateCheckerService.GetCurrentVersion(), out var have) && have < need
            ? $"needs WGS {e.MinWgsVersion} or newer — update WGS first" : null;
    }

    // ── install / remove ─────────────────────────────────────────────────────

    /// <summary>Downloads the plugin, checks its SHA-256, compiles it and registers it. Nothing is kept when any step fails.</summary>
    public async Task<IGamePlugin> InstallAsync(CommunityPluginEntry e)
    {
        if (!SafeId.IsMatch(e.Id) || !SafeFile.IsMatch(e.File) || !Hex64.IsMatch(e.Sha256))
            throw new InvalidOperationException("The list entry is not valid.");
        if (TooOld(e) is { } old) throw new InvalidOperationException($"{e.Name} {old}.");

        using var resp = await _http.GetAsync(_baseUrl + e.File, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentLength > MaxPluginBytes) throw new InvalidOperationException("The plugin file is too large.");
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        if (bytes.Length > MaxPluginBytes) throw new InvalidOperationException("The plugin file is too large.");

        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!hash.Equals(e.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The downloaded file is not the one the WGS owner checked (SHA-256 does not match) — it was not installed.");

        Directory.CreateDirectory(_folder);
        var target = Path.Combine(_folder, e.Id + ".cs");
        var staged = Path.Combine(_folder, e.Id + ".cs.new");
        await System.IO.File.WriteAllBytesAsync(staged, bytes);

        var installed = Installed();
        var previous = installed.FirstOrDefault(i => i.Id == e.Id);
        var (plugin, error) = PluginCompilerService.CompileAndLoad(staged);
        try
        {
            if (plugin == null) throw new InvalidOperationException("The plugin could not be compiled: " + error);
            var existing = GameRegistry.Get(plugin.GameId);
            if (existing != null && plugin.GameId != previous?.GameId)
                throw new InvalidOperationException($"The plugin uses the game id \"{plugin.GameId}\", which {existing.GameName} already has in WGS.");
        }
        catch
        {
            TryDelete(staged);
            throw;
        }

        System.IO.File.Move(staged, target, overwrite: true);
        GameRegistry.Register(plugin);
        installed.RemoveAll(i => i.Id == e.Id);
        installed.Add(new InstalledCommunityPlugin { Id = e.Id, Version = e.Version, Sha256 = hash.ToLowerInvariant(), GameId = plugin.GameId });
        SaveInstalled(installed);
        return plugin;
    }

    /// <summary>Takes the plugin out of WGS and moves its file to the Recycle Bin.</summary>
    public void Remove(string id)
    {
        var installed = Installed();
        var entry = installed.FirstOrDefault(i => i.Id == id);
        if (entry == null) return;
        if (entry.GameId.Length > 0) GameRegistry.Unregister(entry.GameId);
        var file = Path.Combine(_folder, id + ".cs");
        if (System.IO.File.Exists(file))
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        installed.Remove(entry);
        SaveInstalled(installed);
    }

    /// <summary>Keeps a plugin imported from a file, so it is there again after a restart.</summary>
    public static void KeepImported(string dataFolder, string sourceFile, IGamePlugin plugin)
    {
        var folder = FolderFor(dataFolder);
        Directory.CreateDirectory(folder);
        var name = "imported_" + Regex.Replace(plugin.GameId.ToLowerInvariant(), "[^a-z0-9_-]+", "_") + ".cs";
        System.IO.File.Copy(sourceFile, Path.Combine(folder, name), overwrite: true);
    }

    /// <summary>At start: compiles and registers every kept plugin. A plugin that fails, or whose game id is already
    /// taken (a built-in game), is skipped and reported.</summary>
    public static List<string> LoadAll(string dataFolder)
    {
        var problems = new List<string>();
        var folder = FolderFor(dataFolder);
        if (!Directory.Exists(folder)) return problems;
        foreach (var file in Directory.GetFiles(folder, "*.cs").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var (plugin, error) = PluginCompilerService.CompileAndLoad(file);
                if (plugin == null) { problems.Add($"{Path.GetFileName(file)}: {error}"); continue; }
                var existing = GameRegistry.Get(plugin.GameId);
                if (existing != null && existing is not CustomGamePlugin)
                {
                    problems.Add($"{Path.GetFileName(file)}: game id \"{plugin.GameId}\" is already used by {existing.GameName}");
                    continue;
                }
                GameRegistry.Register(plugin);
            }
            catch (Exception ex) { problems.Add($"{Path.GetFileName(file)}: {ex.Message}"); }
        }
        return problems;
    }

    private static void TryDelete(string path)
    {
        try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); } catch { }
    }
}
