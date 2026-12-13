using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace WGS.Games;

/// <summary>
/// Puts single values into the text of a game's settings file and leaves everything else as it is.
/// A file that cannot be read in the expected format is returned unchanged.
/// </summary>
public static class ConfigText
{
    /// <summary>Replaces the line that starts with <paramref name="key"/> ("sv_name", "seta sv_hostname"), or adds it.</summary>
    public static string Line(string text, string key, string line)
    {
        var lines = Split(text);
        var at = lines.FindIndex(l =>
        {
            var t = l.TrimStart();
            return t.Length > key.Length && t.StartsWith(key, StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(t[key.Length]);
        });
        if (at >= 0) lines[at] = line;
        else lines.Add(line);
        return Join(lines);
    }

    public static string Ini(string text, string section, params (string Key, string Value)[] values)
    {
        var lines = Split(text);
        foreach (var (key, value) in values) IniEdit.Set(lines, section, key, IniEdit.Clean(value));
        return Join(lines);
    }

    /// <summary>"key=value" files without sections.</summary>
    public static string Plain(string text, params (string Key, string Value)[] values)
    {
        var lines = Split(text);
        foreach (var (key, value) in values) IniEdit.SetPlain(lines, key, IniEdit.Clean(value));
        return Join(lines);
    }

    public static string Json(string text, Action<JsonObject> edit)
    {
        try
        {
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            if (JsonNode.Parse(text, null, options) is not JsonObject root) return text;
            var before = root.ToJsonString();
            edit(root);
            return root.ToJsonString() == before ? text : root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException) { return text; }
    }

    public static string Xml(string text, Action<XElement> edit)
    {
        try
        {
            var root = XElement.Parse(text, LoadOptions.PreserveWhitespace);
            var before = root.ToString(SaveOptions.DisableFormatting);
            edit(root);
            var after = root.ToString(SaveOptions.DisableFormatting);
            return after == before ? text : after;
        }
        catch (System.Xml.XmlException) { return text; }
    }

    /// <summary>A value for a quoted console setting: one line, no quotation marks.</summary>
    public static string Quoted(string? value) => "\"" + IniEdit.Clean(value).Replace("\"", "") + "\"";

    private static List<string> Split(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static string Join(List<string> lines) => string.Join(Environment.NewLine, lines) + Environment.NewLine;
}
