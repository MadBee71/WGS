using System.IO;
using System.Text.Json;
using WGS.Models;

namespace WGS.Services;

public class ServerEvent
{
    public DateTime Time   { get; set; }   // UTC
    public string   Id     { get; set; } = "";
    public string   Name   { get; set; } = "";
    public string   Event  { get; set; } = "";
    public string   By     { get; set; } = "";
    public string   Detail { get; set; } = "";
    public string   TimeText => Time.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss");
}

/// <summary>
/// History of what happened to each server — started, stopped, crashed, restarted after a crash, updated, backed up,
/// shut down when empty, scheduled tasks — and who or what did it (WGS, a web dashboard user, a Discord user, a
/// schedule, an automatic action). One JSON line per event in WGS_Data\events\yyyy-MM-dd.jsonl, kept for
/// <see cref="KeepDays"/> days. Written where the servers run (the WGS window, or the background service).
/// </summary>
public static class ServerEventLog
{
    public const int KeepDays = 30;

    private static string? _folder;
    private static readonly object _lock = new();
    private static DateTime _lastPrune = DateTime.MinValue;
    private static readonly AsyncLocal<string?> _actor = new();

    /// <summary>Set once by the first service that knows the data folder.</summary>
    public static void Init(string dataFolder) => _folder ??= Path.Combine(dataFolder, "events");

    public static string? Folder => _folder;

    /// <summary>Who is acting in the current call chain ("web: anna", "Discord: bob", "schedule: …", "automatic: …").
    /// Unset means the WGS window or the API token.</summary>
    public static string CurrentActor => _actor.Value ?? "WGS";

    /// <summary>Names who does the work inside the using block: <c>using (ServerEventLog.As("web: anna")) await …;</c></summary>
    public static IDisposable As(string actor)
    {
        var previous = _actor.Value;
        _actor.Value = actor;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => _actor.Value = previous;
    }

    public static void Write(GameServer server, string evt, string detail = "", string? by = null) =>
        Write(server.Id, server.DisplayName, evt, detail, by);

    public static void Write(string serverId, string serverName, string evt, string detail = "", string? by = null)
    {
        if (_folder == null) return;
        var e = new ServerEvent
        {
            Time = DateTime.UtcNow, Id = serverId, Name = serverName, Event = evt,
            By = by ?? CurrentActor, Detail = detail,
        };
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(_folder);
                File.AppendAllText(Path.Combine(_folder, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl"),
                    JsonSerializer.Serialize(e) + Environment.NewLine);
                if (DateTime.UtcNow - _lastPrune > TimeSpan.FromHours(6)) { _lastPrune = DateTime.UtcNow; Prune(); }
            }
        }
        catch { /* the history must never get in the way of running the servers */ }
    }

    /// <summary>Newest first. <paramref name="serverId"/> null = every server.</summary>
    public static List<ServerEvent> Read(string? serverId, int max = 500)
    {
        var list = new List<ServerEvent>();
        if (_folder == null || !Directory.Exists(_folder)) return list;
        try
        {
            foreach (var file in Directory.GetFiles(_folder, "*.jsonl").OrderByDescending(f => f))
            {
                string[] lines;
                lock (_lock) lines = File.ReadAllLines(file);
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    ServerEvent? e;
                    try { e = JsonSerializer.Deserialize<ServerEvent>(lines[i]); } catch { continue; }
                    if (e == null || (serverId != null && e.Id != serverId)) continue;
                    list.Add(e);
                    if (list.Count >= max) return list;
                }
            }
        }
        catch { }
        return list;
    }

    private static void Prune()
    {
        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-KeepDays);
            foreach (var f in Directory.GetFiles(_folder!, "*.jsonl"))
                if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", null,
                        System.Globalization.DateTimeStyles.None, out var day) && day < cutoff)
                    File.Delete(f);
        }
        catch { }
    }
}
