using System.IO;
using System.IO.Compression;
using Newtonsoft.Json;
using WGS.Games;
using WGS.Models;

namespace WGS.Services;

public class BackupEntry
{
    public string FilePath      { get; set; } = string.Empty;
    public string ServerName    { get; set; } = string.Empty;
    public DateTime CreatedAt   { get; set; }
    public long SizeBytes       { get; set; }
    public bool IsIncremental   { get; set; }
    /// <summary>Full path of the backup this one's diff is relative to. Empty for full backups.</summary>
    public string BaseFilePath  { get; set; } = string.Empty;
    /// <summary>Favorited backups are exempt from automatic retention/age cleanup — the user has
    /// to delete them explicitly. Community-requested (SkOODaT, Discord): "pin" a backup before a
    /// major update so it never gets swept away by retention limits.</summary>
    public bool IsFavorite      { get; set; }
    public string SizeText => SizeBytes > 1_000_000
        ? $"{SizeBytes / 1_000_000.0:F1} MB"
        : $"{SizeBytes / 1_000.0:F0} KB";
}

internal record FileState(string RelPath, long Length, long WriteTicks);
// Layout names what the file list is made of; backups with different layouts never share an incremental chain.
internal record BackupSidecar(bool IsIncremental, string BaseFileName, List<FileState> Files, string? Layout = null);

public class BackupService
{
    private readonly ConfigService _config;
    public string BackupRoot => _config.BackupPath;

    public BackupService(ConfigService config)
    {
        _config    = config;
        Directory.CreateDirectory(config.BackupPath);
    }

    private const string DeletedMarkerEntry = "__deleted.txt";

    // Some games keep their saves in the Windows user profile instead of the install folder. Those files are stored
    // under this prefix and restored to the profile of whoever runs the restore, i.e. the account that runs the server.
    private const string LocalAppDataPrefix = "__localappdata__";
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    // Same for games that keep their data in the roaming profile (7 Days to Die: %AppData%\7DaysToDie).
    private const string AppDataPrefix = "__appdata__";
    private static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    // And for games that keep it in %UserProfile%\AppData\LocalLow (Unity games: The Forest, Sons of the Forest).
    private const string LocalLowPrefix = "__locallow__";
    internal static string LocalLow => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");

    // And for games that keep it in the user's Documents folder (Arma Reforger: Documents\My Games\ArmaReforger).
    private const string DocumentsPrefix = "__documents__";
    private static string Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    private static bool IsDocumentsEntry(string entry) =>
        entry.StartsWith(DocumentsPrefix + "\\", StringComparison.Ordinal) || entry.StartsWith(DocumentsPrefix + "/", StringComparison.Ordinal);

    private static bool IsLocalLowEntry(string entry) =>
        entry.StartsWith(LocalLowPrefix + "\\", StringComparison.Ordinal) || entry.StartsWith(LocalLowPrefix + "/", StringComparison.Ordinal);

    private static bool IsAppDataEntry(string entry) =>
        entry.StartsWith(AppDataPrefix + "\\", StringComparison.Ordinal) || entry.StartsWith(AppDataPrefix + "/", StringComparison.Ordinal);

    private static bool IsUnder(string file, string folder) =>
        folder.Length > 0 && Path.GetFullPath(file).StartsWith(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalAppDataEntry(string entry) =>
        entry.StartsWith(LocalAppDataPrefix + "\\", StringComparison.Ordinal) || entry.StartsWith(LocalAppDataPrefix + "/", StringComparison.Ordinal);

    // Project Zomboid keeps worlds in its own data folder (%UserProfile%\Zomboid or -cachedir=). Those files are stored
    // under this prefix and restored to the data folder the server uses at the time of the restore.
    private const string PzDataPrefix = "__pzdata__";

    private static bool IsPzDataEntry(string entry) =>
        entry.StartsWith(PzDataPrefix + "\\", StringComparison.Ordinal) || entry.StartsWith(PzDataPrefix + "/", StringComparison.Ordinal);

    /// <summary>The plugin when this is a Project Zomboid server backed up the default way (no own backup paths).</summary>
    private static ProjectZomboidPlugin? PzDefaultBackup(GameServer server) =>
        string.IsNullOrWhiteSpace(server.BackupSavePath) ? GameRegistry.Get(server.GameId) as ProjectZomboidPlugin : null;

    private static string ToEntryName(GameServer server, string file)
    {
        if (PzDefaultBackup(server) != null)
        {
            var data = ProjectZomboidPlugin.GetDataDirectory(server);
            if (IsUnder(file, data)) return Path.Combine(PzDataPrefix, Path.GetRelativePath(data, file));
        }
        if (!IsUnder(file, server.InstallPath) && IsUnder(file, LocalAppData))
            return Path.Combine(LocalAppDataPrefix, Path.GetRelativePath(LocalAppData, file));
        if (!IsUnder(file, server.InstallPath) && IsUnder(file, AppData))
            return Path.Combine(AppDataPrefix, Path.GetRelativePath(AppData, file));
        if (!IsUnder(file, server.InstallPath) && IsUnder(file, LocalLow))
            return Path.Combine(LocalLowPrefix, Path.GetRelativePath(LocalLow, file));
        if (!IsUnder(file, server.InstallPath) && IsUnder(file, Documents))
            return Path.Combine(DocumentsPrefix, Path.GetRelativePath(Documents, file));
        return Path.GetRelativePath(server.InstallPath, file);
    }

    private static string ToFullPath(GameServer server, string entry) =>
        IsLocalAppDataEntry(entry) ? Path.Combine(LocalAppData, entry[(LocalAppDataPrefix.Length + 1)..])
        : IsAppDataEntry(entry)    ? Path.Combine(AppData, entry[(AppDataPrefix.Length + 1)..])
        : IsLocalLowEntry(entry)   ? Path.Combine(LocalLow, entry[(LocalLowPrefix.Length + 1)..])
        : IsDocumentsEntry(entry)  ? Path.Combine(Documents, entry[(DocumentsPrefix.Length + 1)..])
        : IsPzDataEntry(entry)     ? Path.Combine(ProjectZomboidPlugin.GetDataDirectory(server), entry[(PzDataPrefix.Length + 1)..])
        : Path.Combine(server.InstallPath, entry);

    public async Task<BackupEntry> CreateBackupAsync(GameServer server)
    {
        if (!Directory.Exists(server.InstallPath))
            throw new DirectoryNotFoundException("Install directory not found: " + server.InstallPath);

        var safeName  = string.Join("_", server.DisplayName.Split(Path.GetInvalidFileNameChars()));
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var outDir    = Path.Combine(BackupRoot, server.Id);
        Directory.CreateDirectory(outDir);
        var zipBase = $"{safeName}_{timestamp}";

        // Snapshot current file state for every resolved backup entry (directories, single
        // files, and wildcard patterns are all supported — see ResolveBackupFiles).
        var current = new Dictionary<string, FileState>();
        foreach (var file in ResolveBackupFiles(server))
        {
            var rel = ToEntryName(server, file);
            var fi  = new FileInfo(file);
            if (!fi.Exists) continue; // a running server can remove a file while the list is being made
            current[rel] = new FileState(rel, fi.Length, fi.LastWriteTimeUtc.Ticks);
        }

        string? layout = null;
        if (PzDefaultBackup(server) is { } pz)
        {
            var profile = pz.BackupProfileName(server);
            var data = ProjectZomboidPlugin.GetDataDirectory(server);
            if (!current.Keys.Any(IsPzDataEntry))
                throw new InvalidOperationException(
                    $"Nothing to back up yet: there is no Project Zomboid world \"{profile}\" in {data}. Start the server once first.");
            layout = $"pz|{data}|{profile}".ToLowerInvariant();
        }

        // Decide full vs incremental
        var existing = GetBackupsForServer(server); // newest first
        var previous = existing.FirstOrDefault();
        int sinceFull = 0;
        bool hasFullAncestor = false;
        foreach (var b in existing)
        {
            if (!b.IsIncremental) { hasFullAncestor = true; break; }
            sinceFull++;
        }
        var fullEveryN = Math.Max(1, server.FullBackupEveryN);
        bool makeFull = !server.UseIncrementalBackups || previous == null || !hasFullAncestor || sinceFull >= fullEveryN - 1;

        Dictionary<string, FileState> prevFiles = new();
        if (!makeFull && previous != null)
            prevFiles = LoadSidecar(previous.FilePath)?.Files.ToDictionary(f => f.RelPath) ?? new();

        // The first backup that reaches outside the install folder starts a new chain: continuing an older one would
        // list everything that is no longer backed up as "deleted", and a restore would then remove those files.
        if (!makeFull && ((current.Keys.Any(IsLocalAppDataEntry) && !prevFiles.Keys.Any(IsLocalAppDataEntry))
                          || (current.Keys.Any(IsAppDataEntry) && !prevFiles.Keys.Any(IsAppDataEntry))
                          || (current.Keys.Any(IsLocalLowEntry) && !prevFiles.Keys.Any(IsLocalLowEntry))
                          || (current.Keys.Any(IsDocumentsEntry) && !prevFiles.Keys.Any(IsDocumentsEntry))))
        {
            makeFull = true;
            prevFiles = new();
        }

        // A chain never continues across a change in what is backed up (another set of files, world or data folder):
        // the files that dropped out would be recorded as "deleted", and a restore would remove them.
        if (!makeFull && LoadSidecar(previous!.FilePath)?.Layout != layout)
        {
            makeFull = true;
            prevFiles = new();
        }

        // A full backup with no files in it protects nothing. Say so instead of reporting "Done: 0 KB".
        if (makeFull && current.Count == 0)
            throw new InvalidOperationException(
                "Nothing to back up: none of the folders WGS saves for this game exist or they are empty. " +
                "If the game keeps its data somewhere else, put its folder in 'Backup paths' in the server's settings.");

        var toInclude = makeFull
            ? current.Keys.ToList()
            : current.Where(kv => !prevFiles.TryGetValue(kv.Key, out var old)
                                   || old.Length != kv.Value.Length || old.WriteTicks != kv.Value.WriteTicks)
                     .Select(kv => kv.Key).ToList();
        var deleted = makeFull ? [] : prevFiles.Keys.Where(k => !current.ContainsKey(k)).ToList();

        // Reserve a name of our own: two backups in the same second (a schedule and a manual one, Backup All)
        // used to pick the same name - the second failed and its clean-up then deleted the first one's zip.
        string zipPath = "";
        FileStream? zipFile = null;
        for (int n = 1; zipFile == null; n++)
        {
            zipPath = Path.Combine(outDir, n == 1 ? zipBase + ".zip" : $"{zipBase}_{n}.zip");
            try { zipFile = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (n < 100 && File.Exists(zipPath)) { }
        }

        try
        {
            await Task.Run(() =>
            {
                using var zip = new ZipArchive(zipFile, ZipArchiveMode.Create);
                foreach (var rel in toInclude)
                {
                    var full = ToFullPath(server, rel);
                    if (!File.Exists(full)) continue;
                    if (!IsPzDataEntry(rel)) zip.CreateEntryFromFile(full, rel, CompressionLevel.Optimal);
                    else if (!TryAddOpenFile(zip, full, rel)) current.Remove(rel);
                }
                if (deleted.Count > 0)
                {
                    var entry = zip.CreateEntry(DeletedMarkerEntry);
                    using var s = entry.Open();
                    using var w = new StreamWriter(s);
                    foreach (var d in deleted) w.WriteLine(d);
                }
            });
        }
        catch
        {
            zipFile.Dispose();
            try { File.Delete(zipPath); } catch { }   // only ever our own, just-created file
            throw;
        }

        SaveSidecar(zipPath, new BackupSidecar(!makeFull, makeFull ? "" : previous!.FilePath, current.Values.ToList(), layout));

        var info = new FileInfo(zipPath);

        var entry = new BackupEntry
        {
            FilePath      = zipPath,
            ServerName    = server.DisplayName,
            CreatedAt     = DateTime.Now,
            SizeBytes     = info.Length,
            IsIncremental = !makeFull,
            BaseFilePath  = makeFull ? "" : previous!.FilePath,
        };

        ApplyRetentionPolicy(server, server.BackupRetention);
        ServerEventLog.Write(server, "Backup created",
            $"{Path.GetFileName(zipPath)} ({entry.SizeText}{(entry.IsIncremental ? ", incremental" : "")})");
        return entry;
    }

    /// <summary>Adds a file the running server may have open for writing. False if it disappeared meanwhile.</summary>
    private static bool TryAddOpenFile(ZipArchive zip, string path, string entryName)
    {
        FileStream source;
        try { source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        using (source)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            entry.LastWriteTime = File.GetLastWriteTime(path) is { Year: >= 1980 and <= 2107 } time ? time : DateTime.Now;
            using var target = entry.Open();
            source.CopyTo(target);
        }
        return true;
    }

    /// <summary>
    /// Moves what a restore is about to replace to WGS-replaced-saves in the data folder. The whole world folder goes:
    /// map pieces newer than the backup must not stay mixed into the restored world. Nothing is deleted, and if
    /// something cannot be moved, what already was is moved back. Returns the folder, or null if there was nothing.
    /// </summary>
    private static string? SetAsideProjectZomboidData(string data, IEnumerable<string> entries)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var parts = entry.Split('\\', '/'); // prefix, then the path inside the data folder
            if (parts.Length > 4 && parts[1] == "Saves" && parts[2] == "Multiplayer")
            {
                targets.Add(Path.Combine(parts[1], parts[2], parts[3]));
                continue;
            }
            var relative = Path.Combine(parts[1..]);
            targets.Add(relative);
            // A journal left from the current database must not be applied to the restored one.
            if (relative.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
                foreach (var suffix in new[] { "-journal", "-wal", "-shm" }) targets.Add(relative + suffix);
        }

        var aside = Path.Combine(data, "WGS-replaced-saves", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var relative in targets)
            {
                var from = Path.Combine(data, relative);
                if (!Directory.Exists(from) && !File.Exists(from)) continue;
                var to = Path.Combine(aside, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Directory.Move(from, to); // moves files too
                moved.Add((from, to));
            }
        }
        catch (Exception ex)
        {
            foreach (var (from, to) in Enumerable.Reverse(moved))
                try { Directory.Move(to, from); } catch { }
            throw new IOException($"Nothing was restored: the current world could not be set aside. Is the server still running? {ex.Message}", ex);
        }
        return moved.Count > 0 ? aside : null;
    }

    public void ApplyRetentionPolicy(GameServer server, int maxKeep)
    {
        foreach (var old in GetBackupsToDelete(server, maxKeep))
            DeleteBackup(old.FilePath);
    }

    /// <summary>Backups that would be removed by the current retention policy (count + max age), without deleting them.
    /// Never includes a backup that a newer, kept backup still depends on via its incremental chain.</summary>
    public List<BackupEntry> GetBackupsToDelete(GameServer server, int maxKeep)
    {
        var backups = GetBackupsForServer(server); // newest first
        var candidates = new List<BackupEntry>();

        if (maxKeep > 0)
            candidates.AddRange(backups.Skip(maxKeep));

        if (server.BackupMaxAgeDays > 0)
        {
            var cutoff = DateTime.Now.AddDays(-server.BackupMaxAgeDays);
            candidates.AddRange(backups.Where(b => b.CreatedAt < cutoff && !candidates.Contains(b)));
        }

        // Favorited backups are never auto-cleaned, regardless of retention/age settings.
        candidates.RemoveAll(b => b.IsFavorite);

        if (candidates.Count == 0) return candidates;

        // Protect any backup that a kept (non-candidate) backup depends on, walking its chain.
        var keepFilePaths = backups.Select(b => b.FilePath).Except(candidates.Select(c => c.FilePath)).ToHashSet();
        var byPath = backups.ToDictionary(b => b.FilePath);
        var protected_ = new HashSet<string>();
        foreach (var keptPath in keepFilePaths)
        {
            var b = byPath[keptPath];
            while (b.IsIncremental && !string.IsNullOrEmpty(b.BaseFilePath) && byPath.TryGetValue(b.BaseFilePath, out var baseEntry))
            {
                protected_.Add(baseEntry.FilePath);
                b = baseEntry;
            }
        }

        return candidates.Where(c => !protected_.Contains(c.FilePath)).ToList();
    }

    public Task RestoreBackupAsync(GameServer server, string zipPath) => RestoreAsync(server, zipPath, server);

    /// <summary>
    /// Restores a backup of <paramref name="source"/> into the folder of another server (<paramref name="target"/>,
    /// a new server made from the backup). Refused when the backup holds files outside the server folder
    /// (AppData, Documents, the shared Project Zomboid folder ...): those places are shared by every server of the
    /// game on this PC, so restoring them would overwrite the original server's saves.
    /// </summary>
    public Task RestoreBackupToAsync(GameServer source, string zipPath, GameServer target)
    {
        var shared = SharedLocationEntries(source, zipPath);
        if (shared.Count > 0)
            throw new InvalidOperationException(SharedLocationMessage);
        return RestoreAsync(source, zipPath, target);
    }

    public const string SharedLocationMessage =
        "This game keeps its saves outside the server folder (in Windows' AppData or Documents), in a place every server of "
        + "this game on this PC shares. Restoring the backup as a separate server would overwrite the original server's saves, "
        + "so it can only be restored onto the original server.";

    /// <summary>Entries of the backup (and the backups it builds on) that restore outside the server folder.</summary>
    public List<string> SharedLocationEntries(GameServer source, string zipPath) =>
        ChainEntries(source, zipPath).Where(e => IsAppDataEntry(e) || IsLocalAppDataEntry(e) || IsLocalLowEntry(e)
                                                 || IsDocumentsEntry(e) || IsPzDataEntry(e)).ToList();

    /// <summary>True when the backup (with the backups it builds on) contains <paramref name="relativePath"/> of the
    /// server folder — used to tell a whole-folder backup (a working server by itself) from a saves-only one.</summary>
    public bool BackupContainsFile(GameServer source, string zipPath, string relativePath)
    {
        var want = relativePath.Replace(Path.DirectorySeparatorChar, '/').TrimStart('/');
        return ChainEntries(source, zipPath).Any(e => e.Replace(Path.DirectorySeparatorChar, '/').Equals(want, StringComparison.OrdinalIgnoreCase));
    }

    private List<string> ChainEntries(GameServer source, string zipPath)
    {
        var names = new List<string>();
        foreach (var part in Chain(source, zipPath))
        {
            using var zip = ZipFile.OpenRead(part.FilePath);
            names.AddRange(zip.Entries.Select(e => e.FullName));
        }
        return names;
    }

    // The backup and, when it is incremental, the ones it builds on — oldest (the full one) first.
    private List<BackupEntry> Chain(GameServer owner, string zipPath)
    {
        var all = GetBackupsForServer(owner).ToDictionary(b => b.FilePath);
        if (!all.TryGetValue(zipPath, out var target))
            target = new BackupEntry { FilePath = zipPath, IsIncremental = false };
        var chain = new List<BackupEntry> { target };
        var cursor = target;
        while (cursor.IsIncremental && !string.IsNullOrEmpty(cursor.BaseFilePath) && all.TryGetValue(cursor.BaseFilePath, out var baseEntry))
        {
            chain.Add(baseEntry);
            cursor = baseEntry;
        }
        chain.Reverse();
        return chain;
    }

    // owner = the server the backup belongs to (its backup folder holds the chain); server = where it is restored.
    private async Task RestoreAsync(GameServer owner, string zipPath, GameServer server)
    {
        var all = GetBackupsForServer(owner).ToDictionary(b => b.FilePath);
        if (!all.TryGetValue(zipPath, out var target))
            target = new BackupEntry { FilePath = zipPath, IsIncremental = false };

        // Walk the chain back to the nearest full backup, then restore oldest → newest
        var chain = new List<BackupEntry> { target };
        var cursor = target;
        while (cursor.IsIncremental && !string.IsNullOrEmpty(cursor.BaseFilePath) && all.TryGetValue(cursor.BaseFilePath, out var baseEntry))
        {
            chain.Add(baseEntry);
            cursor = baseEntry;
        }
        chain.Reverse();

        await Task.Run(() =>
        {
            // Opening every part of the chain first also means a damaged one stops the restore before anything changes.
            var pzEntries = new List<string>();
            foreach (var part in chain)
            {
                using var zip = ZipFile.OpenRead(part.FilePath);
                pzEntries.AddRange(zip.Entries.Select(e => e.FullName).Where(IsPzDataEntry));
            }
            string? pzAside = null;
            if (pzEntries.Count > 0)
            {
                if (server.Status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
                    throw new InvalidOperationException(LocalizationService.Instance.RestoreStopFirst);
                if (chain[0].IsIncremental)
                    throw new InvalidOperationException("Nothing was restored: an earlier backup this one builds on is missing, so the world would be incomplete.");
                pzAside = SetAsideProjectZomboidData(ProjectZomboidPlugin.GetDataDirectory(server), pzEntries);
            }

            try
            {
                var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Satisfactory: nothing of the current saves is lost by a restore, replaced files are kept aside
                var aside = server.GameId == "satisfactory" ? SatisfactoryPlugin.NewReplacedSavesFolder() : null;
                void KeepCurrent(string path)
                {
                    if (aside != null && !restored.Contains(Path.GetFullPath(path)))
                        SatisfactoryPlugin.KeepReplacedSave(path, aside);
                }
                foreach (var entry in chain)
                {
                    using var zip = ZipFile.OpenRead(entry.FilePath);
                    var deletedList = new List<string>();
                    foreach (var zipEntry in zip.Entries)
                    {
                        if (zipEntry.FullName == DeletedMarkerEntry)
                        {
                            using var s = zipEntry.Open();
                            using var r = new StreamReader(s);
                            string? line;
                            while ((line = r.ReadLine()) != null)
                                if (!string.IsNullOrWhiteSpace(line)) deletedList.Add(line.Trim());
                            continue;
                        }

                        var dest = ToFullPath(server, zipEntry.FullName);
                        var destDir = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                        KeepCurrent(dest);
                        zipEntry.ExtractToFile(dest, overwrite: true);
                        restored.Add(Path.GetFullPath(dest));
                    }

                    foreach (var rel in deletedList)
                    {
                        try { var p = ToFullPath(server, rel); KeepCurrent(p); restored.Remove(Path.GetFullPath(p)); if (File.Exists(p)) File.Delete(p); }
                        catch { }
                    }
                }

                // Satisfactory loads the newest save of a world, so saves made after the backup must be moved out of the way.
                if (aside != null)
                    SatisfactoryPlugin.SetAsideOtherSaves(restored, aside);
            }
            catch (Exception ex) when (pzAside != null)
            {
                throw new IOException($"Restore failed: {ex.Message} The world as it was before the restore is in {pzAside}", ex);
            }
        });
        ServerEventLog.Write(server, "Backup restored", ReferenceEquals(owner, server) || owner.Id == server.Id
            ? Path.GetFileName(zipPath)
            : $"{Path.GetFileName(zipPath)} from {owner.DisplayName}");
    }

    public List<BackupEntry> GetBackupsForServer(GameServer server)
    {
        var dir = Path.Combine(BackupRoot, server.Id);
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*.zip")
            .Select(f =>
            {
                var i = new FileInfo(f);
                var sidecar = LoadSidecar(f);
                return new BackupEntry
                {
                    FilePath      = f,
                    ServerName    = server.DisplayName,
                    CreatedAt     = i.CreationTime,
                    SizeBytes     = i.Length,
                    IsIncremental = sidecar?.IsIncremental ?? false,
                    BaseFilePath  = sidecar?.BaseFileName ?? "",
                    IsFavorite    = File.Exists(FavoritePath(f)),
                };
            })
            .OrderByDescending(b => b.CreatedAt)
            .ToList();
    }

    public void DeleteBackup(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        try { File.Delete(SidecarPath(path)); } catch { }
        try { File.Delete(FavoritePath(path)); } catch { }
    }

    /// <summary>Marks (or unmarks) a backup as a favorite — favorited backups are excluded from
    /// GetBackupsToDelete regardless of retention/age settings, but can still be deleted manually.</summary>
    public void SetFavorite(string zipPath, bool favorite)
    {
        var path = FavoritePath(zipPath);
        if (favorite) File.WriteAllText(path, "");
        else try { File.Delete(path); } catch { }
    }

    private static string SidecarPath(string zipPath)  => zipPath + ".meta.json";
    private static string FavoritePath(string zipPath) => zipPath + ".favorite";

    private static void SaveSidecar(string zipPath, BackupSidecar sidecar)
    {
        try { File.WriteAllText(SidecarPath(zipPath), JsonConvert.SerializeObject(sidecar)); }
        catch { }
    }

    private static BackupSidecar? LoadSidecar(string zipPath)
    {
        var path = SidecarPath(zipPath);
        if (!File.Exists(path)) return null;
        try { return JsonConvert.DeserializeObject<BackupSidecar>(File.ReadAllText(path)); }
        catch { return null; }
    }

    /// <summary>
    /// Resolves each raw entry from GetSaveDirectories into actual files to back up. An entry
    /// can be:
    ///   - a directory (existing behavior — backed up recursively, every file under it)
    ///   - a single file (e.g. a root-level config file that isn't inside its own directory)
    ///   - a wildcard pattern (e.g. "*.cfg", "configs\*.json") — matched non-recursively against
    ///     files directly in the pattern's parent folder
    /// Entries that don't exist on disk are silently skipped, same as directories always were.
    /// Community-requested (Shmightworks, Discord): lets a custom BackupSavePath pinpoint just
    /// the files that matter instead of always requiring a whole directory.
    /// </summary>
    private static IEnumerable<string> ResolveBackupFiles(GameServer server)
    {
        foreach (var spec in GetSaveDirectories(server))
        {
            if (spec.IndexOfAny(['*', '?']) >= 0)
            {
                var dir     = Path.GetDirectoryName(spec);
                var pattern = Path.GetFileName(spec);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(pattern) || !Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                    yield return file;
            }
            else if (File.Exists(spec))
            {
                yield return spec;
            }
            else if (Directory.Exists(spec))
            {
                foreach (var file in Directory.EnumerateFiles(spec, "*", SearchOption.AllDirectories))
                    yield return file;
            }
            // else: doesn't exist on disk — skipped, same as a missing directory always was
        }
    }

    private static string[] GetSaveDirectories(GameServer server)
    {
        // Per-server custom path takes priority over game defaults
        if (!string.IsNullOrWhiteSpace(server.BackupSavePath))
        {
            return server.BackupSavePath
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => Path.IsPathRooted(p) ? p : Path.Combine(server.InstallPath, p))
                .ToArray();
        }

        return server.GameId switch
        {
            "valheim"          => [Path.Combine(server.InstallPath, "saves")],
            // "Minecraft Java" can run Paper (Server type), which keeps the Nether and End in their own
            // folders next to "world" — they were missing from backups. Missing folders are skipped,
            // so vanilla servers (everything inside "world") are unaffected.
            "minecraft"        => [Path.Combine(server.InstallPath, "world"), Path.Combine(server.InstallPath, "world_nether"),
                                   Path.Combine(server.InstallPath, "world_the_end"), Path.Combine(server.InstallPath, "plugins")],
            // Paper keeps the Nether and End in their own folders next to "world" (missing ones are skipped).
            "minecraft_paper"  => [Path.Combine(server.InstallPath, "world"), Path.Combine(server.InstallPath, "world_nether"),
                                   Path.Combine(server.InstallPath, "world_the_end"), Path.Combine(server.InstallPath, "plugins")],
            "conanexiles"      => [Path.Combine(server.InstallPath, "ConanSandbox", "Saved")],
            "rust"             => [Path.Combine(server.InstallPath, "server")],
            // The server is started without -UserDataFolder, so the game keeps worlds and saves in %AppData%\7DaysToDie\Saves
            // (the folders under the install path are only used if the user set -UserDataFolder themselves).
            "7daystodie"       => [Path.Combine(AppData, "7DaysToDie", "Saves"), Path.Combine(server.InstallPath, "serverconfig.xml"),
                                   Path.Combine(server.InstallPath, "Saves"), Path.Combine(server.InstallPath, "UserDataFolder")],
            // The Forest's dedicated server keeps its worlds (ds\Multiplayer\Slot1...) and Server.cfg in the user profile; every
            // server run by the same Windows user shares it. Checked on a real server.
            "theforest"        => [Path.Combine(LocalLow, "SKS", "TheForestDedicatedServer", "ds", "Multiplayer"),
                                   Path.Combine(LocalLow, "SKS", "TheForestDedicatedServer", "ds", "Server.cfg"),
                                   Path.Combine(server.InstallPath, "saves")],
            // Same layout as The Forest: saves and dedicatedserver.cfg in the user data folder (not checked on a real server).
            "sonsoftheforest"  => [Path.Combine(LocalLow, "Endnight", "SonsOfTheForestDS", "Saves"),
                                   Path.Combine(LocalLow, "Endnight", "SonsOfTheForestDS", "dedicatedserver.cfg"),
                                   Path.Combine(server.InstallPath, "Saves")],
            // New servers run with -profile <install>\profile (data in profile\profile, checked by running the server);
            // servers that ran before keep Documents\My Games\ArmaReforger\profile.
            "armareforger"     => [Path.Combine(server.InstallPath, "ArmaReforgerServer", "Worlds"),
                                   Path.Combine(server.InstallPath, "serverConfig.json"),
                                   ArmaReforgerPlugin.ProfileDataDir(server)],
            // Galaxies live in %AppData%\Avorion\galaxies\<name> (server.ini, admin.xml and the galaxy itself) - checked by running the server.
            "avorion"          => [Path.Combine(AppData, "Avorion", "galaxies",
                                       server.GameSpecificSettings.TryGetValue("galaxyName", out var galaxy) && !string.IsNullOrWhiteSpace(galaxy) ? galaxy : "avorion_galaxy"),
                                   Path.Combine(server.InstallPath, "galaxies")],
            // Worlds and server settings are in %AppData%\Necesse (saves, cfg) - checked by running the server.
            "necesse"          => [Path.Combine(AppData, "Necesse", "saves"), Path.Combine(AppData, "Necesse", "cfg"),
                                   Path.Combine(server.InstallPath, "saves")],
            // ServerConfig.json, Admins.json and the mod config are in LocalLow\Pugstorm\Core Keeper\DedicatedServer (checked by running
            // the server; worlds are expected in the same folder, but the short test did not create one).
            "corekeeper"       => [Path.Combine(LocalLow, "Pugstorm", "Core Keeper", "DedicatedServer"),
                                   Path.Combine(server.InstallPath, "GameID.txt")],
            // Worlds, player data and blueprints; without an entry the whole 13 GB install was copied.
            "empyrion"         => [Path.Combine(server.InstallPath, "Saves"), Path.Combine(server.InstallPath, "dedicated.yaml")],
            // Saves in LocalLow\Sand Sailor Studio\Aska\data\server (checked by running the server); settings in the install.
            "aska"             => [Path.Combine(LocalLow, "Sand Sailor Studio", "Aska", "data", "server"),
                                   Path.Combine(server.InstallPath, "server properties.txt")],
            // Settings, logs and the server_packages files: <install>\home\<game name> (or Documents\<game name> for older servers).
            "ats"              => [new AmericanTruckSimulatorPlugin().DataDir(server.InstallPath)],
            "ets2"             => [new ETS2Plugin().DataDir(server.InstallPath)],
            // worldDataDir ./world/ in the config.json WGS writes (world saves, checked by running the server).
            "echoesofelysium"  => [Path.Combine(server.InstallPath, "world"), Path.Combine(server.InstallPath, "config.json"),
                                   Path.Combine(server.InstallPath, "config")],
            // The server's world: LocalLow\Vector3 Studio\Sunkenland\Worlds\<name>~<GUID> (its admin and ban lists are inside it).
            "sunkenland"       => SunkenlandPlugin.WorldFolder(server) is { } sunkenWorld ? [sunkenWorld] : [],
            // Everything the server writes in its own folder goes to Mist\Saved; the realm itself is kept by the Last Oasis backend.
            // Evrima keeps players and dinosaurs in TheIsle\Saved\PlayerData (TheIslePersistence.db); settings in Game.ini.
            "theisle"          => [Path.Combine(TheIslePlugin.SavedDir(server), "PlayerData"),
                                   Path.Combine(TheIslePlugin.ConfigDir(server), "Game.ini")],
            // Saves in Astro\Saved\SaveGames; server settings next to them in Config\WindowsServer.
            "astroneer"        => [Path.Combine(ASTRONEERPlugin.SavedDir(server), "SaveGames"),
                                   Path.Combine(ASTRONEERPlugin.ConfigDir(server), "AstroServerSettings.ini"),
                                   Path.Combine(ASTRONEERPlugin.ConfigDir(server), "Engine.ini")],
            // Worlds, mods and mod settings: <install>\SaveData (the server is started with -tmlsavedirectory).
            "tmodloader"       => [TModLoaderPlugin.SaveDir(server)],
            "lastoasis" or "lastoasisclassic" => [Path.Combine(server.InstallPath, "Mist", "Saved")],
            "enshrouded"       => [Path.Combine(server.InstallPath, "savegame")],
            // Worlds and the game's own backups are in R5\Saved\SaveProfiles; ServerDescription.json ties the server to its
            // world (WorldIslandId) and keeps the invite code - without it the server starts a new world.
            // Saves are in Bellwright\Saved\SaveGames (the server writes them there; settings are on the command line).
            "bellwright"       => [BellwrightPlugin.SaveGamesDir(server)],
            // Worlds (with the game's own rolling backup) are in saved_worlds; config.json holds the world name and the settings.
            "romestead"        => [RomesteadPlugin.SavedWorldsDir(server), RomesteadPlugin.ConfigFile(server)],
            // Worlds are in <install>\Saves\Worlds; settings.json holds the id of the world the server loads.
            "stormforge"       => [StormforgePlugin.SavesDir(server), StormforgePlugin.SettingsFile(server)],
            "windrose"         => [WindRosePlugin.SaveProfilesDir(server), WindRosePlugin.DescriptionFile(server)],
            // Sapiens is started with --savedir <install>\savedata; the worlds are under sapiens\players.
            "sapiens"          => [Path.Combine(SapiensPlugin.SaveRoot(server), "sapiens", "players"), Path.Combine(SapiensPlugin.SaveRoot(server), "sapiens", "mods")],
            // Started with +server_dir <install>\server_data: server_config.xml and the saves are there.
            "stormworks"       => [StormworksPlugin.DataDir(server)],
            "palworld"         => [Path.Combine(server.InstallPath, "Pal", "Saved", "SaveGames")],
            "ark"              => [Path.Combine(server.InstallPath, "ShooterGame", "Saved")],
            "arksa"            => [Path.Combine(server.InstallPath, "ShooterGame", "Saved")],
            "dayz"             => [Path.Combine(server.InstallPath, "mpmissions")],
            // The server is started with -persistentDataPath <install>\Saves: worlds and the owner's settings are there.
            "vrising"          => [Path.Combine(server.InstallPath, "Saves"),
                                   Path.Combine(server.InstallPath, "VRisingServer_Data", "StreamingAssets", "Settings"),
                                   Path.Combine(server.InstallPath, "save-data")],
            // Worlds are in the user profile, not in the install folder. Only the server's own folders: SaveGames also
            // holds the saves of someone who plays the game on this PC.
            "satisfactory"     => [Path.Combine(SatisfactoryPlugin.SaveGamesPath, "server"),
                                   Path.Combine(SatisfactoryPlugin.SaveGamesPath, "blueprints"),
                                   Path.Combine(SatisfactoryPlugin.SaveGamesPath, $"ServerSettings.{server.ServerPort}.sav"),
                                   Path.Combine(server.InstallPath, "FactoryGame", "Saved", "Config", "WindowsServer")],
            // The world is in the server's data folder, not in the install folder (which Steam can download again, as
            // it can the Workshop mods).
            "projectzomboid"   => GameRegistry.Get(server.GameId) is ProjectZomboidPlugin pz
                                      ? [.. pz.GetBackupPaths(server)]
                                      : [server.InstallPath],
            "terraria"         => [Path.Combine(server.InstallPath, "Worlds")],
            _                  => [server.InstallPath],
        };
    }
}
