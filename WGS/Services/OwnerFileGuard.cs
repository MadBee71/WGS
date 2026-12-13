using System.IO;
using System.Security.Cryptography;

namespace WGS.Services;

/// <summary>
/// Keeps files that the owner may have edited across a Steam update or validation, which would put the game's own
/// version back. "&lt;file&gt;.wgs-shipped" remembers what Steam's version looks like, so that an unedited file still
/// follows the game's updates; when that is not known yet, the file on disk is kept.
/// </summary>
public sealed class OwnerFileGuard
{
    private readonly List<(string Path, byte[] Content, bool Edited)> _files = [];

    public static OwnerFileGuard Capture(string installPath, IReadOnlyList<string> relativePaths)
    {
        var guard = new OwnerFileGuard();
        foreach (var relative in relativePaths)
        {
            var path = Path.Combine(installPath, relative);
            if (!File.Exists(path)) continue;
            var content = File.ReadAllBytes(path);
            var mark = path + ".wgs-shipped";
            var edited = !File.Exists(mark) || File.ReadAllText(mark).Trim() != Hash(content);
            guard._files.Add((path, content, edited));
        }
        return guard;
    }

    /// <summary>Records the files of a new installation: they are exactly what Steam delivered.</summary>
    public static void MarkShipped(string installPath, IReadOnlyList<string> relativePaths)
    {
        foreach (var relative in relativePaths)
        {
            var path = Path.Combine(installPath, relative);
            if (File.Exists(path)) File.WriteAllText(path + ".wgs-shipped", Hash(File.ReadAllBytes(path)));
        }
    }

    /// <param name="validated">Every file was checked against Steam: one that did not change is Steam's version.</param>
    public void Restore(bool validated, Action<string>? log)
    {
        foreach (var (path, content, edited) in _files)
        {
            var now = File.Exists(path) ? File.ReadAllBytes(path) : null;
            if (now != null && now.AsSpan().SequenceEqual(content))
            {
                if (validated) File.WriteAllText(path + ".wgs-shipped", Hash(content));
                continue;
            }
            if (now != null) File.WriteAllText(path + ".wgs-shipped", Hash(now));
            if (!edited) continue;   // an unedited file follows the game
            if (now != null) File.WriteAllBytes(path + ".from-update", now);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
            log?.Invoke($"[WGS] Kept your {Path.GetFileName(path)}. The version from the update is next to it as {Path.GetFileName(path)}.from-update.");
        }
    }

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));
}
