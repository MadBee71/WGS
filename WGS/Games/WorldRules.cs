using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WGS.Games;

/// <summary>Helpers for the world-rule fields of games that keep their rules in a JSON file.</summary>
public static class WorldRules
{
    /// <summary>A number typed by a user; both "1.5" and "1,5" are accepted.</summary>
    public static bool TryNumber(string text, out double value) =>
        double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    public static JObject ReadObject(string path) => JObject.Parse(File.ReadAllText(path).TrimStart('﻿'));

    public static void Write(string path, JObject json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".wgs-tmp";
        File.WriteAllText(tmp, json.ToString(Formatting.Indented), new UTF8Encoding(false));
        IniEdit.BackupOnce(path);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Writes the values set in WGS into a JSON settings file and leaves everything else as it is. What a key held before
    /// WGS first wrote it is remembered in "&lt;file&gt;.wgs-state"; a value cleared in WGS (null) puts that back.
    /// Nothing is touched when no value is set and WGS has never written one.
    /// </summary>
    public static void Overlay(string path, IReadOnlyDictionary<string, JToken?> values)
    {
        var statePath = path + ".wgs-state";
        var state = File.Exists(statePath) ? ReadObject(statePath) : new JObject();
        if (values.Values.All(v => v == null) && !state.HasValues) return;

        var json = File.Exists(path) ? ReadObject(path) : new JObject();
        var before = json.ToString(Formatting.None);
        foreach (var (key, value) in values)
        {
            if (value != null)
            {
                if (state[key] == null)
                    state[key] = json.ContainsKey(key) ? new JObject { ["was"] = json[key]!.DeepClone() } : new JObject();
                json[key] = value.DeepClone();
            }
            else if (state[key] is JObject old)
            {
                if (old.ContainsKey("was")) json[key] = old["was"]!.DeepClone();
                else json.Remove(key);
                state.Remove(key);
            }
        }
        if (json.ToString(Formatting.None) != before) Write(path, json);
        if (state.HasValues) File.WriteAllText(statePath, state.ToString(Formatting.Indented));
        else if (File.Exists(statePath)) File.Delete(statePath);
    }
}
