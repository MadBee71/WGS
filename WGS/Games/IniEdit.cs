using System.IO;
using System.Text;

namespace WGS.Games;

/// <summary>
/// Small helper for plugins that must put settings into a game's own ini file. Keeps comments, other sections and
/// other keys as they are, and writes the file in one step (temporary file, then replace) without a BOM.
/// </summary>
public static class IniEdit
{
    /// <summary>Sets key=value inside [section]; adds the key (or the section) when missing.</summary>
    public static void Set(List<string> lines, string section, string key, string value)
    {
        var start = lines.FindIndex(l => l.Trim().Equals($"[{section}]", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.Add($"[{section}]");
            lines.Add($"{key}={value}");
            return;
        }
        var end = start + 1;
        while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
        for (var i = start + 1; i < end; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith(';') || t.StartsWith('#')) continue;
            var eq = lines[i].IndexOf('=');
            if (eq > 0 && lines[i][..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { lines[i] = $"{key}={value}"; return; }
        }
        var at = end;
        while (at > start + 1 && lines[at - 1].Trim().Length == 0) at--;
        lines.Insert(at, $"{key}={value}");
    }

    /// <summary>
    /// For plain "key=value" files without sections (Squad's Server.cfg): replaces the first uncommented line of the key,
    /// or adds the line at the end.
    /// </summary>
    public static void SetPlain(List<string> lines, string key, string value)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith("//") || t.StartsWith(';') || t.StartsWith('#')) continue;
            var eq = t.IndexOf('=');
            if (eq > 0 && t[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { lines[i] = $"{key}={value}"; return; }
        }
        lines.Add($"{key}={value}");
    }

    /// <summary>Sets an array-type key: one "key=value" line per value (replaces the key's existing lines).</summary>
    public static void SetMany(List<string> lines, string section, string key, IEnumerable<string> values)
    {
        var start = lines.FindIndex(l => l.Trim().Equals($"[{section}]", StringComparison.OrdinalIgnoreCase));
        if (start >= 0)
        {
            var end = start + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
            for (var i = end - 1; i > start; i--)
            {
                var t = lines[i].TrimStart();
                if (t.StartsWith(';') || t.StartsWith('#')) continue;
                var eq = t.IndexOf('=');
                if (eq > 0 && t[..eq].Trim().TrimStart('+', '-', '.', '!').Equals(key, StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(i);
            }
        }
        var list = values.ToList();
        if (list.Count == 0) return;
        Set(lines, section, key, list[0]);
        // Set() put the first value in place (existing key or new); the rest follow it.
        var first = lines.FindIndex(l => { var t = l.TrimStart(); var eq = t.IndexOf('='); return eq > 0 && t[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase); });
        for (var i = 1; i < list.Count; i++) lines.Insert(first + i, $"{key}={list[i]}");
    }

    /// <summary>
    /// Keeps the game's own file as it was before WGS first changed it: copies it to "<file>.wgs-backup" once (never over an
    /// existing backup). Settings someone had set by hand are then never lost for good.
    /// </summary>
    public static void BackupOnce(string file)
    {
        try
        {
            var bak = file + ".wgs-backup";
            if (File.Exists(file) && !File.Exists(bak)) File.Copy(file, bak);
        }
        catch { /* a backup that cannot be made must never stop the server from starting */ }
    }
    /// <summary>Removes line breaks so a value cannot start a new line in the file.</summary>
    public static string Clean(string? v) => (v ?? "").Replace("\r", "").Replace("\n", "");

    /// <summary>
    /// Reads <paramref name="file"/> (or <paramref name="seed"/> when the file does not exist yet, or nothing),
    /// lets <paramref name="edit"/> change the lines and writes the result to <paramref name="file"/>.
    /// </summary>
    public static void Apply(string file, string? seed, Action<List<string>> edit)
    {
        List<string> lines =
            File.Exists(file) ? File.ReadAllLines(file).ToList() :
            seed != null && File.Exists(seed) ? File.ReadAllLines(seed).ToList() : [];
        edit(lines);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".wgs-tmp";
        File.WriteAllText(tmp, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
        BackupOnce(file);
        File.Move(tmp, file, true);
    }
}
