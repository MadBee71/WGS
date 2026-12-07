using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using WGS.Games;
using WGS.Models;

namespace WGS.Services;

public class ServerInstance
{
    public GameServer Server { get; }
    public Process? Process { get; set; }
    public DateTime? StartTime { get; set; }
    public ObservableCollection<ConsoleMessage> Log { get; } = [];
    // Lock protecting Log for concurrent read (GetLog HTTP handler) vs write (process output threads)
    public readonly object LogLock = new();
    public int RestartCount { get; set; }
    public CancellationTokenSource DailyRestartCts { get; } = new();
    public nint JobHandle { get; set; } = nint.Zero;

    /// <summary>True when WGS reads this run's output, i.e. the server was not reattached or given its own window.</summary>
    public bool CapturesOutput;

    /// <summary>Set by "Show window": WGS stops hiding the server's own windows.</summary>
    public volatile bool WindowShownByUser;

    /// <summary>Set while Stop is in progress, so the game exiting by itself isn't handled as a crash.</summary>
    public volatile bool StopRequested;

    /// <summary>1 while a Stop is in progress; a second one waits for it instead of repeating it.</summary>
    public int StopStarted;

    /// <summary>Times of recent crashes (last 10 minutes). Used for crash-loop detection.</summary>
    public List<DateTime> CrashTimes { get; } = [];

    /// <summary>Only allocated for Valheim — see ValheimPlayerTracker for why.</summary>
    public ValheimPlayerTracker? ValheimPlayers { get; }

    /// <summary>Only allocated for Factorio — see FactorioPlayerTracker for why.</summary>
    public FactorioPlayerTracker? FactorioPlayers { get; }

    /// <summary>Only allocated for Minecraft Java Edition (any mod loader) — see MinecraftPlayerTracker for why.</summary>
    public MinecraftPlayerTracker? MinecraftPlayers { get; }

    /// <summary>Only allocated for Enshrouded — see EnshroudedPlayerTracker for why.</summary>
    public EnshroudedPlayerTracker? EnshroudedPlayers { get; }

    /// <summary>The last tick rate the server wrote into its output (see IGamePlugin.ParseTickRateLogLine) and when.</summary>
    public (TickRate Rate, DateTime AtUtc)? LogTickRate;

    public ServerInstance(GameServer server)
    {
        Server = server;
        server.PlayerCountUnknown = true;   // a count from an earlier run says nothing about this one
        if (server.GameId == "valheim") ValheimPlayers = new ValheimPlayerTracker();
        if (server.GameId == "factorio") FactorioPlayers = new FactorioPlayerTracker();
        if (server.GameId == "enshrouded") EnshroudedPlayers = new EnshroudedPlayerTracker();
        if (GameRegistry.Get(server.GameId) is MinecraftPluginBase) MinecraftPlayers = new MinecraftPlayerTracker();
    }

    public TimeSpan Uptime => StartTime.HasValue ? DateTime.Now - StartTime.Value : TimeSpan.Zero;

    private const int MaxLogLines = 500;
    // Number of lines already trimmed off the front of Log. A line's absolute number is _logTrimmed + its index,
    // which stays valid as the 500-line window slides — remote/web console clients poll by absolute number.
    private int _logTrimmed;
    public void AddToLog(ConsoleMessage msg)
    {
        lock (LogLock)
        {
            Log.Add(msg);
            while (Log.Count > MaxLogLines) { Log.RemoveAt(0); _logTrimmed++; }
        }
    }
    public List<ConsoleMessage> GetLogSnapshot() { lock (LogLock) return Log.ToList(); }

    /// <summary>Lines with absolute number >= offset, plus the offset to ask for next time. An offset the buffer has
    /// already trimmed past starts at the oldest line still held; an offset ahead of the log (the client polled a
    /// previous run of this server) starts over from the oldest line.</summary>
    public (List<ConsoleMessage> Lines, int NextOffset) GetLogSince(int offset)
    {
        lock (LogLock)
        {
            var total = _logTrimmed + Log.Count;
            var start = offset > total ? 0 : Math.Max(0, offset - _logTrimmed);
            return (Log.Skip(start).ToList(), total);
        }
    }
}

public class ServerManagerService
{
    // CSI sequences (colors, cursor movement) and OSC sequences (terminal title-set, used by
    // FXServer/txAdmin) — both leak through as garbled text in the embedded console otherwise.
    private static readonly Regex AnsiEscapeRegex = new(@"\x1B\[[0-9;]*[a-zA-Z]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)", RegexOptions.Compiled);
    private readonly NetworkMonitorService _network;
    private readonly ConfigService _config;
    private readonly ConcurrentDictionary<string, ServerInstance> _running = new();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    public event Action<string, ConsoleMessage>? LogReceived;
    public event Action<string, ServerStatus>?  StatusChanged;
    /// <summary>Fired when a server has crashed too many times and auto-restart gives up.</summary>
    public event Action<string>? CrashLimitReached;
    /// <summary>Fired when a server's ports were automatically reassigned because they were in use.</summary>
    public event Action<GameServer>? PortsReassigned;
    /// <summary>Fired when starting a server created its RCON password (Rust, Minecraft), so that it gets saved.</summary>
    public event Action<GameServer>? RconPasswordGenerated;

    /// <summary>Wired by MainViewModel to the same ServerViewModel.RestartCommand the manual Restart
    /// button and the Scheduled tab use — runs a full restart (backup-on-shutdown, update-on-start,
    /// backup-on-start, per that server's settings) instead of a bare process stop/start. Without
    /// this, RunDailyRestartAsync's daily restart would silently skip those settings (reported by
    /// Shmightworks, Discord, 22.9.2026).</summary>
    public Func<GameServer, Task>? FullRestartHook { get; set; }

    /// <summary>Wired by MainViewModel to the same StartCommand the manual Start button uses — runs
    /// BackupOnStart/UpdateOnStart/workshop-mod-injection (via IServerBackend) instead of the bare
    /// process launch this class does on its own. Used only for the crash-loop auto-restart below,
    /// which needs just the "start" half (the process already exited on its own — there is nothing
    /// to stop, so FullRestartHook's stop-then-start would be wrong here). Unlike FullRestartHook,
    /// this falls back to the pre-existing bare StartAsync if unset, since auto-restart failing
    /// silently after a crash would be worse than the missing-backup bug this fixes — crash
    /// recovery must never become a no-op (reported by Shmightworks, Discord, 22.9.2026, same bug
    /// class as the Daily Restart/Scheduled tab fix).</summary>
    public Func<GameServer, Task>? StartOnlyHook { get; set; }

    public ServerManagerService(ConfigService config, NetworkMonitorService network)
    {
        _config  = config;
        _network = network;
        ServerEventLog.Init(config.AppDataPath);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (!App.IsRestartingForUpdate) KillAll(); };
    }

    /// <summary>The tick rate the server last wrote into its output, if it did so in the last 3 minutes.</summary>
    public TickRate? GetLogTickRate(string serverId) =>
        _running.TryGetValue(serverId, out var inst) && inst.LogTickRate is { } t && DateTime.UtcNow - t.AtUtc < TimeSpan.FromMinutes(3)
            ? t.Rate : null;

    public ServerInstance? GetInstance(string serverId)
        => _running.TryGetValue(serverId, out var i) ? i : null;

    public int RunningCount => _running.Count;

    public List<GameServer> RunningServers => _running.Values.Select(i => i.Server).ToList();

    public GameServer? GetServer(string serverId)
        => _running.TryGetValue(serverId, out var i) ? i.Server : null;

    /// <summary>Other currently-running servers in the same group and of the same game, used for ban-list sync.</summary>
    public IEnumerable<GameServer> GetRunningGroupSiblings(GameServer server)
        => _running.Values
            .Select(i => i.Server)
            .Where(s => s.Id != server.Id
                     && s.GameId == server.GameId
                     && !string.IsNullOrEmpty(server.GroupId)
                     && s.GroupId == server.GroupId);

    /// <summary>
    /// Called once at WGS startup for every saved server. If the server has a persisted
    /// RunningPid and a matching process is still alive (WGS was closed while the game
    /// server kept running), reattach to it so Status/Stop/Kill work again. Otherwise
    /// clears the stale PID.
    /// </summary>
    public bool TryReattach(GameServer server)
    {
        if (server.RunningPid <= 0) return false;
        try
        {
            var p = Process.GetProcessById(server.RunningPid);
            if (p.HasExited)
            {
                server.RunningPid = 0;
                return false;
            }

            var plugin = GameRegistry.Get(server.GameId);
            var exeName = plugin != null ? Path.GetFileNameWithoutExtension(plugin.Executable) : null;
            var legacyName = (plugin as IConsoleLogPlugin)?.LegacyProcessName;
            if (!string.IsNullOrEmpty(exeName) && !string.Equals(p.ProcessName, exeName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(p.ProcessName, legacyName, StringComparison.OrdinalIgnoreCase))
            {
                // PID was recycled by an unrelated process â€” not actually our server.
                server.RunningPid = 0;
                return false;
            }

            var inst = new ServerInstance(server) { Process = p, StartTime = SafeStartTime(p) };
            try { p.EnableRaisingEvents = true; } catch { }
            p.Exited += (_, _) =>
            {
                if (!_running.TryGetValue(server.Id, out var current) || !ReferenceEquals(current, inst)) return; // stopped or replaced
                server.RunningPid = 0;
                _running.TryRemove(server.Id, out _);
                SetStatus(server, ServerStatus.Stopped);
                if (!inst.StopRequested)   // a Stop of its own writes "Stopped"
                    ServerEventLog.Write(server, "Stopped unexpectedly", "the reattached process exited", "game server");
            };
            _running[server.Id] = inst;
            _network.RegisterServer(server.Id, p.Id);
            SetStatus(server, ServerStatus.Running);
            ServerEventLog.Write(server, "Reattached", $"still running after WGS restarted (PID {p.Id})", "WGS");
            var msg = new ConsoleMessage { Text = $"[WGS] 🔌 Reattached to running process (PID {p.Id}) after WGS restart.", Type = ConsoleMessageType.Info };
            inst.AddToLog(msg);
            LogReceived?.Invoke(server.Id, msg);
            _ = WarnIfRconUnreachableAsync(server, GameRegistry.Get(server.GameId), inst);
            return true;
        }
        catch
        {
            server.RunningPid = 0;
            return false;
        }
    }

    private static DateTime? SafeStartTime(Process p)
    {
        try { return p.StartTime; } catch { return null; }
    }

    private static string SettingsSnapshot(GameServer server)
        => string.Join("\n", (server.GameSpecificSettings ?? new()).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value));

    public async Task StartAsync(GameServer server)
    {
        var plugin = GameRegistry.Get(server.GameId);
        if (plugin == null) throw new InvalidOperationException("Unknown game: " + server.GameId);
        if (plugin.SupportEndedNote is { } ended) throw new InvalidOperationException(ended);

        // A plugin may fill in settings while checking or preparing the start (e.g. a generated password); save then.
        var settingsBefore = SettingsSnapshot(server);
        var validationError = plugin.ValidateBeforeStart(server);
        if (validationError != null) throw new InvalidOperationException(validationError);

        SetStatus(server, ServerStatus.Starting);

        try { Directory.CreateDirectory(server.InstallPath); } catch { }
        var hadRconPassword = !string.IsNullOrWhiteSpace(server.RconPassword);
        await plugin.PreStartAsync(server);
        if ((!hadRconPassword && !string.IsNullOrWhiteSpace(server.RconPassword)) || SettingsSnapshot(server) != settingsBefore)
            RconPasswordGenerated?.Invoke(server);

        // Pre-flight: kill any zombie instance of THIS server's own executable.
        // Must match on the resolved install-path exe, not just process name â€” two
        // servers running the same game (e.g. two Palworld instances) share a process
        // name, and killing by name alone would kill the other server's process.
        var inst0 = new ServerInstance(server);
        _running[server.Id] = inst0;
        var exeName = Path.GetFileNameWithoutExtension(plugin.Executable);
        if (!string.IsNullOrEmpty(exeName))
        {
            var expectedExePath = Path.Combine(server.InstallPath, plugin.Executable);
            var otherRunningPids = _running.Values
                .Where(i => i.Server.Id != server.Id)
                .Select(i => i.Process?.Id ?? 0)
                .ToHashSet();

            var zombies = Process.GetProcessesByName(exeName)
                                 .Where(p =>
                                 {
                                     try
                                     {
                                         if (p.HasExited || otherRunningPids.Contains(p.Id)) return false;
                                         var path = p.MainModule?.FileName;
                                         return path != null &&
                                                string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedExePath),
                                                    StringComparison.OrdinalIgnoreCase);
                                     }
                                     catch { return false; }
                                 })
                                 .ToList();
            foreach (var z in zombies)
            {
                try
                {
                    z.Kill(entireProcessTree: true);
                    z.WaitForExit(3000);
                    var msg = new ConsoleMessage { Text = $"[PRE-FLIGHT] Killed leftover process {exeName} (PID {z.Id})", Type = ConsoleMessageType.Warning };
                    inst0.AddToLog(msg);
                    LogReceived?.Invoke(server.Id, msg);
                }
                catch { /* process already gone */ }
            }
            if (zombies.Count > 0)
                await Task.Delay(1000); // brief pause so OS releases ports
        }

        if (plugin is SatisfactoryPlugin && await Task.Run(SatisfactoryPlugin.KeepSafetyCopy) is { } safetyNote)
        {
            var msg = new ConsoleMessage { Text = safetyNote, Type = ConsoleMessageType.Info };
            inst0.AddToLog(msg);
            LogReceived?.Invoke(server.Id, msg);
        }

        // Pre-flight: auto-reassign ports if any are in use
        var conflictingPorts = PortCheckerService.CheckServerPorts(server).Where(r => !r.IsAvailable).ToList();
        if (conflictingPorts.Any() && server.LastStarted == null)
        {
            int oldGame  = server.ServerPort;
            int oldQuery = server.QueryPort;
            int oldRcon  = server.RconPort;

            // Find a free offset (up to 1000) where all ports are available
            int offset = 1;
            while (offset < 1000)
            {
                bool ok = true;
                if (!PortCheckerService.CheckPort(oldGame + offset, "UDP").IsAvailable)  { ok = false; }
                if (ok && oldQuery > 0 && !PortCheckerService.CheckPort(oldQuery + offset, "UDP").IsAvailable) { ok = false; }
                if (ok && oldRcon  > 0 && !PortCheckerService.CheckPort(oldRcon  + offset, "TCP").IsAvailable) { ok = false; }
                if (ok) break;
                offset++;
            }

            if (offset < 1000)
            {
                server.ServerPort = oldGame  + offset;
                if (oldQuery > 0) server.QueryPort = oldQuery + offset;
                if (oldRcon  > 0) server.RconPort  = oldRcon  + offset;

                var msg = new ConsoleMessage
                {
                    Text = $"[WGS] Ports in use — automatically reassigned: game {oldGame}→{server.ServerPort}" +
                           (oldQuery > 0 ? $", query {oldQuery}→{server.QueryPort}" : "") +
                           (oldRcon  > 0 ? $", rcon {oldRcon}→{server.RconPort}"   : ""),
                    Type = ConsoleMessageType.Warning
                };
                inst0.AddToLog(msg);
                LogReceived?.Invoke(server.Id, msg);
                PortsReassigned?.Invoke(server);
            }
            else
            {
                // Could not find free ports â€” warn and proceed anyway
                foreach (var r in conflictingPorts)
                {
                    var w = new ConsoleMessage { Text = $"[PRE-FLIGHT] ⚠ {r.Message}", Type = ConsoleMessageType.Warning };
                    inst0.AddToLog(w);
                    LogReceived?.Invoke(server.Id, w);
                }
            }
        }
        else if (conflictingPorts.Any())
        {
            // Not the first start for this server — leave the saved ports alone, just warn clearly
            // so the user can fix it manually (stop the conflicting process, or change the port).
            foreach (var r in conflictingPorts)
            {
                var w = new ConsoleMessage
                {
                    Text = $"[PRE-FLIGHT] ⚠ {r.Message} — fix it in Settings or stop whatever else is using that port.",
                    Type = ConsoleMessageType.Warning
                };
                inst0.AddToLog(w);
                LogReceived?.Invoke(server.Id, w);
            }
        }

        var args = plugin.BuildStartArguments(server);
        if (!string.IsNullOrWhiteSpace(server.Gslt))       args += $" +sv_setsteamaccount {server.Gslt}";
        if (!string.IsNullOrWhiteSpace(server.CustomArgs)) args += $" {server.CustomArgs.Replace(Environment.NewLine, " ")}";
        var resolvedExe = plugin.GetExecutable(server);
        var exe  = Path.Combine(server.InstallPath, resolvedExe);

        // If primary exe missing, try auto-detect from install folder
        if (!File.Exists(exe))
        {
            var found = TryFindExecutable(server.InstallPath, resolvedExe);
            if (found != null)
                exe = found;
            else if (!resolvedExe.Contains(Path.DirectorySeparatorChar) && !Path.HasExtension(resolvedExe))
                // Bare command name with no extension/path (e.g. "java" for the Minecraft family) —
                // not something WGS installed itself, so don't look for it inside InstallPath at
                // all; let Process.Start resolve it from the system PATH like any other command.
                exe = resolvedExe;
            else if (Path.IsPathRooted(resolvedExe) && File.Exists(resolvedExe))
                // Absolute path (e.g. a custom Java executable the user configured) — use directly.
                exe = resolvedExe;
            else
                throw new FileNotFoundException(
                    $"Server executable not found: could not resolve \"{resolvedExe}\" in {server.InstallPath} " +
                    "or as an absolute path. If this is a Java-based server, check the plugin's \"Java executable\" " +
                    "setting — leave it empty to use the system default instead of a specific path.");
        }

        // Wrap .bat/.cmd files with cmd.exe so stdout/stderr can be captured
        var ext = Path.GetExtension(exe);
        if (ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            args = $"/c \"{exe}\" {args}";
            exe  = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        }

        // WorkingDirectory must be the exe's own folder (not just InstallPath) — but a bare PATH
        // command (e.g. "java") has no directory component at all, so GetDirectoryName returns ""
        // (not null), which would otherwise launch with WGS's own folder as the working directory
        // instead of the server's. Plugins can override via GetWorkingDirectory() when the exe lives
        // in a sub-folder but the server must run from install root (e.g. Project Zomboid).
        var exeDirRaw = Path.GetDirectoryName(exe);
        var exeDir = plugin.GetWorkingDirectory(server)
                     ?? (string.IsNullOrEmpty(exeDirRaw) ? server.InstallPath : exeDirRaw);

        // SteamClientAppId == 0 means "don't write steam_appid.txt or set Steam env vars"
        // SteamClientAppId > 0 means explicit override; otherwise fall back to SteamAppId
        var steamFileId = plugin.SteamClientAppId;
        var steamEnvId  = plugin.SteamClientAppId > 0 ? plugin.SteamClientAppId : plugin.SteamAppId;

        if (steamFileId > 0)
        {
            try { File.WriteAllText(Path.Combine(exeDir, "steam_appid.txt"), steamFileId.ToString()); }
            catch { }
        }

        var native = plugin.UseNativeConsole;
        var redirect = !native && !HasOwnHiddenConsole(plugin);
        var psi = new ProcessStartInfo
        {
            FileName               = exe,
            Arguments              = args,
            WorkingDirectory       = exeDir,
            UseShellExecute        = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError  = redirect,
            RedirectStandardInput  = redirect,
            CreateNoWindow         = !native,
            // WindowStyle.Hidden sets STARTF_USESHOWWINDOW|SW_HIDE in STARTUPINFO.
            // This propagates to AllocConsole() AND to Windows Terminal so the tab
            // is created hidden rather than stealing focus.
            WindowStyle            = native ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
            StandardOutputEncoding = redirect ? System.Text.Encoding.UTF8 : null,
            StandardErrorEncoding  = redirect ? System.Text.Encoding.UTF8 : null,
        };

        // Steam environment variables â€” skip if plugin explicitly set SteamClientAppId = 0
        if (steamFileId > 0)
        {
            psi.EnvironmentVariables["SteamAppId"]          = steamEnvId.ToString();
            psi.EnvironmentVariables["SteamOverlayGameId"]  = steamEnvId.ToString();
            psi.EnvironmentVariables["SteamGameId"]         = steamEnvId.ToString();
        }

        foreach (var kvp in plugin.GetProcessEnvironmentVariables(server))
            psi.EnvironmentVariables[kvp.Key] = kvp.Value;

        var inst = inst0;

        // The "ignore Ctrl+C" flag is inherited by child processes — make sure the game can receive Ctrl+C (see ConsoleCtrlHelper).
        ConsoleCtrlHelper.EnsureCtrlCEnabled();
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

        // Some engines (Unity/Rust) write the same line to both stdout and stderr.
        // Suppress duplicates seen within a 200 ms window across both streams.
        var _recentLines = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();

        void AddLog(string text, ConsoleMessageType type, bool dedupe = true)
        {
            // FXServer/txAdmin (and some other engines) colorize stdout with ANSI escape
            // codes even when piped to a non-tty — strip them or the embedded console
            // renders raw escape sequences as garbled text instead of plain lines.
            text = AnsiEscapeRegex.Replace(text, "");
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var threshold = System.Diagnostics.Stopwatch.Frequency / 5; // 200 ms
            if (dedupe)
            {
                if (_recentLines.TryGetValue(text, out var seen) && (now - seen) < threshold) return;
                _recentLines[text] = now;
            }
            inst.ValheimPlayers?.OnLogLine(text);
            inst.FactorioPlayers?.OnLogLine(text);
            inst.MinecraftPlayers?.OnLogLine(text);
            inst.EnshroudedPlayers?.OnLogLine(text);
            if (plugin.ParseTickRateLogLine(text) is { } tick) inst.LogTickRate = (tick, DateTime.UtcNow);
            var msg = new ConsoleMessage { Text = text, Type = type };
            inst.AddToLog(msg);
            LogReceived?.Invoke(server.Id, msg);
        }

        var stdoutSeen = false;

        // A line the console does not show is still read for the tick rate (Arma Reforger's stats line is hidden).
        bool IsHiddenLine(string line)
        {
            if (!plugin.IsNoiseLine(line)) return false;
            if (plugin.ParseTickRateLogLine(line) is { } tick) inst.LogTickRate = (tick, DateTime.UtcNow);
            return true;
        }

        // A plugin whose log file holds everything stdout has and more: stdout is held until the file is found, then
        // dropped; if the file never turns up the held lines are shown after all (see IConsoleLogPlugin).
        var logFileReplacesStdout = !native && plugin is IConsoleLogPlugin { LogFileReplacesStdout: true };
        var heldStdout = new List<string>();
        var heldLock = new object();
        var logFileOpened = false;
        var logFollowEnded = false;
        var logGaveUp = false;

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (logFileReplacesStdout)
            {
                lock (heldLock)
                {
                    if (logFileOpened) return;                       // the file has these lines
                    if (!logFollowEnded)
                    {
                        if (heldStdout.Count < 5000) heldStdout.Add(e.Data);
                        return;
                    }
                }
            }
            else stdoutSeen = true;
            if (IsHiddenLine(e.Data)) return;
            AddLog(e.Data, DetectType(e.Data));
        };

        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (IsHiddenLine(e.Data)) return;
            AddLog(e.Data, ConsoleMessageType.Error);
        };

        proc.Exited += async (_, _) =>
        {
            try
            {
                // Only an exit of the run that is still registered (a crash or an external kill) needs handling here.
                // StopAsync/KillAsync unregister the run and set Stopped themselves, and a fast Stop -> Start (restart,
                // health check, log watch, update) can start the new process before this old Exited event arrives. The
                // server object is shared, so reacting here would overwrite or unregister the new run.
                if (!_running.TryGetValue(server.Id, out var current) || !ReferenceEquals(current, inst)) return;

                // A clean stop (Ctrl+C or a local console) in progress: StopAsync finishes the cleanup and sets Stopped, this is not a crash.
                if (inst.StopRequested) return;

                SetStatus(server, ServerStatus.Stopped);
                server.RunningPid = 0;
                string exitCode;
                try { exitCode = $"exit code {proc.ExitCode}"; } catch { exitCode = "exit code unknown"; }

                if (!server.AutoRestart || !_running.ContainsKey(server.Id))
                {
                    ServerEventLog.Write(server, "Stopped unexpectedly", $"{exitCode}; auto-restart is off", "game server");
                    _running.TryRemove(server.Id, out _);
                    return;
                }

                // â”€â”€ Crash-loop detection â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
                var now = DateTime.Now;
                inst.CrashTimes.Add(now);
                // Forget crashes older than 10 minutes
                inst.CrashTimes.RemoveAll(t => (now - t).TotalMinutes > 10);

                int maxRetries = server.AutoRestartMaxRetries > 0 ? server.AutoRestartMaxRetries : 5;

                if (inst.CrashTimes.Count > maxRetries)
                {
                    var giveUp = new ConsoleMessage
                    {
                        Text = $"[WGS] â›” Server crashed {inst.CrashTimes.Count}Ã— in 10 min (limit {maxRetries}). Auto-restart disabled.",
                        Type = ConsoleMessageType.Error
                    };
                    inst.AddToLog(giveUp);
                    LogReceived?.Invoke(server.Id, giveUp);
                    server.AutoRestart = false;
                    SetStatus(server, ServerStatus.Error);
                    _running.TryRemove(server.Id, out _);
                    ServerEventLog.Write(server, "Stopped unexpectedly",
                        $"{exitCode}; {inst.CrashTimes.Count} times in 10 min — auto-restart turned off", "game server");
                    CrashLimitReached?.Invoke(server.Id);
                    return;
                }

                int delaySec = server.AutoRestartDelaySec > 0 ? server.AutoRestartDelaySec : 10;
                inst.RestartCount++;
                ServerEventLog.Write(server, "Stopped unexpectedly",
                    $"{exitCode}; restarting in {delaySec} s (crash {inst.CrashTimes.Count}/{maxRetries} in 10 min)", "game server");
                var delayMsg = new ConsoleMessage
                {
                    Text = $"[WGS] âš  Server stopped unexpectedly (crash #{inst.CrashTimes.Count}/{maxRetries}). Restarting in {delaySec}s...",
                    Type = ConsoleMessageType.Warning
                };
                inst.AddToLog(delayMsg);
                LogReceived?.Invoke(server.Id, delayMsg);

                await Task.Delay(delaySec * 1000);
                await WaitForPortsFreeAsync(server);

                // Re-check: user might have disabled auto-restart during the delay
                if (!server.AutoRestart || !_running.ContainsKey(server.Id))
                {
                    _running.TryRemove(server.Id, out _);
                    return;
                }

                using (ServerEventLog.As("automatic: restart after a crash"))
                {
                    if (StartOnlyHook != null) await StartOnlyHook(server);
                    else await StartAsync(server);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WGS] Exited handler error for {server.Id}: {ex.Message}");
            }
        };

        if (_config.OptimizeRamBeforeStart)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            try
            {
                foreach (var p in Process.GetProcesses())
                    try { EmptyWorkingSet(p.Handle); } catch { }
            }
            catch { }
        }

        var startedUtc = DateTime.UtcNow;
        try
        {
            proc.Start();
        }
        catch (Win32Exception ex)
        {
            _running.TryRemove(server.Id, out _);
            SetStatus(server, ServerStatus.Error);
            var errMsg = new ConsoleMessage
            {
                Text = $"[ERR] Failed to start server process: {ex.Message}",
                Type = ConsoleMessageType.Error
            };
            LogReceived?.Invoke(server.Id, errMsg);
            // ERROR_ELEVATION_REQUIRED: the server program itself asks for administrator rights (SCUM does).
            if (ex.NativeErrorCode == 740)
                LogReceived?.Invoke(server.Id, new ConsoleMessage
                {
                    Text = "[ERR] This server program asks for administrator rights. Start WGS as administrator (right-click → Run as administrator), or run WGS as a Windows service.",
                    Type = ConsoleMessageType.Error
                });
            throw;
        }

        if (!native)
        {
            if (redirect)
            {
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                inst0.CapturesOutput = true;
            }

            // Output is captured in WGS â€” hide any window the process creates.
            // CreateNoWindow only suppresses the console host; some servers (e.g. Rust)
            // still create a Win32 window via AllocConsole/CreateWindow internally.
            // Poll until the window appears, then hide it completely.
            _ = HideServerWindowsAsync(proc, () => inst.WindowShownByUser);

            // Servers that write to their own (hidden) console instead of stdout: show their log file. If the lines
            // do arrive on stdout (WGS started from a console), the file isn't repeated.
            if (plugin is IConsoleLogPlugin logPlugin)
            {
                var (folder, pattern) = logPlugin.GetConsoleLog(server);
                var follow = FollowLogFileAsync(proc, folder, pattern, f => logPlugin.IsRunLog(f, startedUtc), () => stdoutSeen || logGaveUp, line =>
                {
                    if (logGaveUp) return;   // stdout has been shown instead
                    // The log file is the only source of these lines, so a line repeated in it is shown as often as it is written.
                    if (logPlugin.FormatLogLine(line) is { } text) AddLog(text, DetectType(text), dedupe: !logFileReplacesStdout);
                }, () =>
                {
                    lock (heldLock) { if (!logGaveUp) { logFileOpened = true; heldStdout.Clear(); } }
                });

                if (logFileReplacesStdout)
                {
                    // A log file that has not appeared after a minute is not going to: stop waiting for it.
                    _ = Task.Delay(TimeSpan.FromSeconds(60)).ContinueWith(_ =>
                    {
                        lock (heldLock) { if (!logFileOpened) logGaveUp = true; }
                    });

                    _ = follow.ContinueWith(_ =>
                    {
                        // The file never turned up (or the run ended first): show what stdout had after all.
                        List<string> unshown;
                        lock (heldLock)
                        {
                            logFollowEnded = true;
                            unshown = logFileOpened ? [] : [.. heldStdout];
                            heldStdout.Clear();
                        }
                        foreach (var text in unshown)
                            if (!IsHiddenLine(text)) AddLog(text, DetectType(text));
                    });
                }
            }
        }
        else
        {
            // Native-console server: has its own useful console window.
            // Minimize to taskbar without stealing focus â€” user can open it with Console button.
            _ = ApplyWindowStyleAsync(proc, SW_SHOWMINNOACTIVE, 20);
        }

        // Apply CPU affinity
        if (server.CpuAffinityMask != 0)
        {
            try { proc.ProcessorAffinity = (IntPtr)server.CpuAffinityMask; } catch { }
        }

        // Apply process priority
        try
        {
            proc.PriorityClass = server.ProcessPriority switch
            {
                "AboveNormal" => ProcessPriorityClass.AboveNormal,
                "High"        => ProcessPriorityClass.High,
                "BelowNormal" => ProcessPriorityClass.BelowNormal,
                "RealTime"    => ProcessPriorityClass.RealTime,
                _             => ProcessPriorityClass.Normal,
            };
        }
        catch { }

        inst.Process   = proc;
        inst.StartTime = DateTime.Now;
        server.LastStarted = DateTime.Now;
        server.RunningPid  = proc.Id;

        // Apply RAM limit via Windows Job Object
        if (server.MaxRamMb > 0)
            inst.JobHandle = JobObjectService.ApplyRamLimit(proc, server.MaxRamMb);

        // Schedule daily restart if enabled
        if (server.DailyRestartEnabled)
            _ = RunDailyRestartAsync(server, inst);

        // Register with bandwidth tracking
        _network.RegisterServer(server.Id, proc.Id);

        // Add firewall rules
        if (server.FirewallAutoManage)
            FirewallService.AddRules(server);

        SetStatus(server, ServerStatus.Running);
        ServerEventLog.Write(server, "Started", $"PID {proc.Id}");
        _ = WarnIfRconUnreachableAsync(server, plugin, inst);
    }

    /// <summary>Follows the newest log file the run creates, line by line, until the process has exited.</summary>
    private static async Task FollowLogFileAsync(Process proc, string folder, string pattern, Func<FileInfo, bool> isRunLog,
        Func<bool> notNeeded, Action<string> onLine, Action? onOpened = null)
    {
        try
        {
            FileInfo? file = null;
            while (file == null)
            {
                if (proc.HasExited || notNeeded()) return;
                await Task.Delay(500);
                if (Directory.Exists(folder))
                    file = new DirectoryInfo(folder).GetFiles(pattern)
                        .Where(isRunLog)
                        .OrderByDescending(f => f.CreationTimeUtc).FirstOrDefault();
            }

            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            onOpened?.Invoke();
            var partial = new System.Text.StringBuilder();
            var buffer = new char[4096];
            while (!notNeeded())
            {
                var exited = proc.HasExited; // read the rest once more after the exit
                int count;
                while ((count = await reader.ReadAsync(buffer)) > 0)
                    for (var i = 0; i < count; i++)
                    {
                        if (buffer[i] == '\n')
                        {
                            onLine(partial.ToString().TrimEnd('\r'));
                            partial.Clear();
                        }
                        else partial.Append(buffer[i]);
                    }
                if (exited) break;
                await Task.Delay(500);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The console just stays without the log; the server is not affected.
        }
    }

    public async Task StopAsync(GameServer server)
    {
        if (!_running.TryGetValue(server.Id, out var inst))
        {
            // WGS may have been restarted while this server kept running â€” fall back
            // to killing the orphaned PID we persisted to disk.
            await KillOrphanedPidAsync(server);
            return;
        }

        // A second Stop while one is running (a restart, a scheduled task) waits for it: asking a server that is already
        // saving and shutting down once more would fail, and that failure would kill it in the middle of the save.
        if (Interlocked.Exchange(ref inst.StopStarted, 1) == 1)
        {
            while (Volatile.Read(ref inst.StopStarted) == 1) await Task.Delay(500);
            return;
        }
        try
        {
            inst.StopRequested = true;   // from here on the server exiting is not a crash
            await StopInstanceAsync(server, inst);
        }
        catch
        {
            inst.StopRequested = false;
            throw;
        }
        finally { Volatile.Write(ref inst.StopStarted, 0); }
    }

    private async Task StopInstanceAsync(GameServer server, ServerInstance inst)
    {
        SetStatus(server, ServerStatus.Stopping);

        var plugin = GameRegistry.Get(server.GameId);

        // Optional per-server "save before stop" RCON command — runs before the plugin's own
        // stop command/process kill, for games where stopping doesn't already trigger a save.
        if (plugin?.HasRcon == true && !string.IsNullOrWhiteSpace(server.SaveCommandBeforeStop)
            && inst.Process?.HasExited == false)
        {
            await TrySendSaveCommandAsync(server, plugin);
        }

        var stopCmd = plugin?.GetStopCommand(server);

        // Native-console games don't redirect stdin — StandardInput is null and must not be written to
        var nativeConsole = plugin?.UseNativeConsole == true;
        if (stopCmd != null && !nativeConsole && (!HasOwnHiddenConsole(plugin) || TypesCommands(plugin)) && inst.Process?.HasExited == false)
        {
            var timeout = plugin!.StopCommandTimeoutSeconds;
            var asked = false;
            if (TypesCommands(plugin))
                asked = (await ConsoleCtrlHelper.TryTypeLineAsync(inst.Process, stopCmd)).Ok;
            else
            {
                try { await inst.Process.StandardInput.WriteLineAsync(stopCmd); asked = true; }
                catch { }
            }
            // A server WGS reattached to (after its own restart) has no input to write to — use RCON if there is one.
            if (!asked && plugin.HasRcon && plugin.GetRconPassword(server).Length > 0)
                asked = await TrySendRconCommandAsync(server, plugin, [stopCmd]);

            if (asked)
            {
                if (timeout > 5) Report(inst, "[WGS] Asked the server to save and exit, waiting for it...", ConsoleMessageType.Info);
                var deadline = DateTime.UtcNow.AddSeconds(timeout);
                while (inst.Process?.HasExited == false && DateTime.UtcNow < deadline)
                    await Task.Delay(200);
                if (timeout > 5)
                {
                    if (inst.Process?.HasExited == false)
                        Report(inst, $"[WGS] The server did not exit in {timeout} s — killing it.", ConsoleMessageType.Warning);
                    else
                        Report(inst, "[WGS] Server exited.", ConsoleMessageType.Info);
                }
            }
            else if (inst.Process?.HasExited == false)
                Report(inst, "[WGS] ⚠ The stop command could not be sent (the server was started before WGS was last restarted), "
                    + "so it is killed without a clean shutdown — anything not yet saved is lost.", ConsoleMessageType.Warning);
        }

        // For games with no stdin stop command but a known RCON one (e.g. Project Zomboid's
        // "quit") — send it and wait for the process to exit on its own (saving a large world takes
        // a while) before falling through to the kill below.
        var rconStopCmd = plugin?.GetRconStopCommand(server);
        if (stopCmd == null && rconStopCmd != null && plugin?.HasRcon == true && inst.Process?.HasExited == false)
        {
            if (await TrySendRconCommandAsync(server, plugin, rconStopCmd))
            {
                Report(inst, "[WGS] Asked the server to shut down over RCON, waiting for it...", ConsoleMessageType.Info);
                for (var i = 0; i < RconStopTimeoutSeconds && inst.Process?.HasExited == false; i++)
                    await Task.Delay(1000);
                if (inst.Process?.HasExited == false)
                    Report(inst, $"[WGS] The server did not exit in {RconStopTimeoutSeconds} s — killing it.", ConsoleMessageType.Warning);
                else
                    Report(inst, "[WGS] Server exited.", ConsoleMessageType.Info);
            }
            else if (inst.Process?.HasExited == false)
                Report(inst, "[WGS] ⚠ RCON did not accept the connection, so the server is killed without a clean shutdown — anything not yet saved is lost. "
                    + "Check that RCON is enabled on the server and that its port and password match the ones in WGS. A server that is still starting does not answer yet.",
                    ConsoleMessageType.Warning);
        }

        // Some games (currently Palworld) expose their own graceful-shutdown command through a
        // REST API instead of stdin or RCON — same "already-working mechanism, just not wired
        // into Stop" situation as the RCON branch above, using the exact command path the in-app
        // console's "!stop" already sends successfully.
        if (stopCmd == null && rconStopCmd == null && plugin is IRestCommandPlugin restCmd
            && inst.Process?.HasExited == false)
        {
            try { await restCmd.TrySendRestCommandAsync(server, "stop"); } catch { }
            for (var i = 0; i < 10 && inst.Process?.HasExited == false; i++)
                await Task.Delay(1000);
        }

        // Servers with a local console of their own (Soulmask): save and exit through it. Saving a large world takes
        // a while, so this waits much longer than the command branches above before the kill below.
        if (plugin is ILocalConsolePlugin localConsole && inst.Process?.HasExited == false)
        {
            void Note(string text, ConsoleMessageType type)
            {
                var m = new ConsoleMessage { Text = text, Type = type };
                inst.AddToLog(m);
                LogReceived?.Invoke(server.Id, m);
            }
            inst.StopRequested = true;
            var (ok, reply) = await localConsole.SendConsoleCommandAsync(server, localConsole.ConsoleStopCommand);
            if (ok)
            {
                Note("[WGS] Asked the server to save and exit, waiting for it...", ConsoleMessageType.Info);
                for (var i = 0; i < localConsole.ConsoleStopTimeoutSeconds && inst.Process?.HasExited == false; i++)
                    await Task.Delay(1000);
                if (inst.Process?.HasExited == false)
                    Note($"[WGS] The server did not exit in {localConsole.ConsoleStopTimeoutSeconds} s — killing it.", ConsoleMessageType.Warning);
                else
                    Note("[WGS] Server exited.", ConsoleMessageType.Info);
            }
            else Note($"[WGS] {reply} Killing the server without saving.", ConsoleMessageType.Warning);
        }

        // Games with no stop command that save and exit on Ctrl+C (Valheim, Dragonwilds): ask for a clean shutdown and
        // wait for it. If the game doesn't exit, fall through to the kill below exactly as before.
        if (plugin?.UseCtrlCStop == true && inst.Process?.HasExited == false)
        {
            void Note(string text, ConsoleMessageType type)
            {
                var m = new ConsoleMessage { Text = text, Type = type };
                inst.AddToLog(m);
                LogReceived?.Invoke(server.Id, m);
            }
            inst.StopRequested = true;
            Note("[WGS] Stopping the server cleanly (Ctrl+C)...", ConsoleMessageType.Info);
            var (exited, error) = await ConsoleCtrlHelper.TryGracefulStopAsync(inst.Process, TimeSpan.FromSeconds(plugin.CtrlCStopTimeoutSeconds));
            if (exited) Note("[WGS] Server exited cleanly.", ConsoleMessageType.Info);
            else Note($"[WGS] Clean shutdown did not work ({error}) — killing the server.", ConsoleMessageType.Warning);
        }

        inst.DailyRestartCts.Cancel();
        _running.TryRemove(server.Id, out _);
        _network.UnregisterServer(server.Id);
        if (server.FirewallAutoManage) FirewallService.RemoveRules(server);

        bool forced = inst.Process?.HasExited == false;
        if (forced)
            inst.Process!.Kill(entireProcessTree: true);

        server.RunningPid = 0;
        SetStatus(server, ServerStatus.Stopped);
        ServerEventLog.Write(server, "Stopped", forced ? "did not exit by itself, so the process was ended" : "");
    }

    private const int RconStopTimeoutSeconds = 90;
    private static readonly TimeSpan RconOpenWait = TimeSpan.FromMinutes(15);

    private void Report(ServerInstance inst, string text, ConsoleMessageType type)
    {
        var message = new ConsoleMessage { Text = text, Type = type };
        inst.AddToLog(message);
        LogReceived?.Invoke(inst.Server.Id, message);
    }

    /// <summary>For games Stop can only shut down over RCON: tells the owner after the start if RCON does not work, while
    /// there is still time to fix it, rather than only when Stop has to kill the server.</summary>
    private async Task WarnIfRconUnreachableAsync(GameServer server, IGamePlugin? plugin, ServerInstance inst)
    {
        if (plugin?.HasRcon != true || plugin.GetStopCommand(server) != null || plugin.GetRconStopCommand(server) == null) return;
        bool Over() => !_running.TryGetValue(server.Id, out var current) || !ReferenceEquals(current, inst)
                       || inst.StopRequested || inst.Process?.HasExited != false;
        try
        {
            var port = plugin.GetRconPort(server);
            var giveUp = DateTime.UtcNow + RconOpenWait;   // large worlds and first-start downloads take long
            while (DateTime.UtcNow < giveUp && !ProcessNetworkTracker.GetListeningPortsForPid(server.RunningPid).Contains(port))
            {
                await Task.Delay(TimeSpan.FromSeconds(15));
                if (Over()) return;
            }

            // Two attempts only: some servers ban an address that keeps failing the password.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt == 1 ? 10 : 60));
                if (Over()) return;
                if (await TrySendRconCommandAsync(server, plugin, [])) return;
            }
            if (Over()) return;
            Report(inst, "[WGS] ⚠ RCON is not answering, so Stop cannot shut this server down cleanly: it would be killed and anything not yet saved lost. "
                + "Check that RCON is enabled on the server and that its port and password match the ones in WGS.", ConsoleMessageType.Warning);
        }
        catch { /* only a warning — never in the way of the server */ }
    }

    private static string RconAddress(GameServer server)
        => string.IsNullOrEmpty(server.ServerIp) || server.ServerIp == "0.0.0.0" ? "127.0.0.1" : server.ServerIp;

    private static Task TrySendSaveCommandAsync(GameServer server, IGamePlugin plugin)
        => TrySendRconCommandAsync(server, plugin, [server.SaveCommandBeforeStop], server.SaveCommandDelaySeconds);

    /// <summary>Best-effort: connects over RCON once and sends one or more commands in order over
    /// that same connection (e.g. ARK's "SaveWorld" then "DoExit"), ignoring any failure (the
    /// server may not have RCON enabled/reachable at all — not fatal, just skip it). Shared by the
    /// optional per-server "save before stop" command and plugins' <see cref="IGamePlugin.GetRconStopCommand"/>.
    /// postDelaySeconds only applies after the last command.</summary>
    private static async Task<bool> TrySendRconCommandAsync(GameServer server, IGamePlugin plugin, string[] commands, int postDelaySeconds = 0)
    {
        var protocol = RconService.ProtocolFor(plugin, server);
        var ip = RconAddress(server);
        var port = plugin.EngineFamily switch
        {
            "fivem"    => server.ServerPort,
            "battleye" => server.RconPort > 0 ? server.RconPort : 19999,
            _          => plugin.GetRconPort(server),
        };

        using var rcon = new RconService(protocol);
        try
        {
            var ok = await rcon.ConnectAsync(ip, port, plugin.GetRconPassword(server));
            if (!ok) return false;
            for (var i = 0; i < commands.Length; i++)
            {
                // A command that took too long to answer (a big save) leaves the connection unusable — open a new one.
                if (i > 0 && !rcon.IsConnected) await rcon.ConnectAsync(ip, port, plugin.GetRconPassword(server));
                await rcon.SendCommandAsync(commands[i]);
                // Brief gap between a save-type command and the stop that follows it — some
                // engines' save is fire-and-forget and needs a moment before it's safe to exit.
                if (i < commands.Length - 1)
                    await Task.Delay(2000);
            }
            if (postDelaySeconds > 0)
                await Task.Delay(postDelaySeconds * 1000);
            return true;
        }
        catch { return false; /* best-effort — a failed RCON command shouldn't block stopping the server */ }
    }

    /// <summary>
    /// Polls whether a killed server's ports have actually been released by the OS before a
    /// restart tries to rebind them — a hard Kill doesn't guarantee the socket is free
    /// immediately, and Windows can hold onto it far longer than a short fixed delay accounts
    /// for. Both the manual/daily restart path (previously a blind 3s delay) and the crash-loop
    /// auto-restart (previously the fixed AutoRestartDelaySec, default 10s) could otherwise keep
    /// retrying straight into "port already in use" until the crash-loop limit gave up entirely
    /// (reported by rushin, Discord forum "Valheim Server Restart issue", 17.9.2026 — needed
    /// roughly a minute before the ports were free again).
    /// </summary>
    public async Task WaitForPortsFreeAsync(GameServer server, int maxWaitSeconds = 60)
    {
        var ports = new[] { server.ServerPort, server.QueryPort, server.SteamPort, server.RconPort }
            .Where(p => p > 0).Distinct().ToArray();
        if (ports.Length == 0) return;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(maxWaitSeconds);
        var warned = false;
        while (DateTime.UtcNow < deadline)
        {
            if (Array.TrueForAll(ports, IsPortFree)) return;
            if (!warned)
            {
                warned = true;
                InjectLogLine(server.Id, "[WGS] Waiting for ports to be released by the OS before restarting...", ConsoleMessageType.System);
            }
            await Task.Delay(1000);
        }
        InjectLogLine(server.Id, $"[WGS] Ports still appear in use after {maxWaitSeconds}s — starting anyway.", ConsoleMessageType.Warning);
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            using var udp = new UdpClient(port);
        }
        catch (SocketException) { return false; }

        try
        {
            using var tcp = new TcpListener(IPAddress.Any, port);
            tcp.Start();
        }
        catch (SocketException) { return false; }

        return true;
    }

    /// <summary>
    /// Kills a process by the PID persisted on the server model, used when WGS lost its
    /// in-memory ServerInstance (e.g. after WGS itself was restarted) but the game server
    /// process is still alive in the background.
    /// </summary>
    private Task KillOrphanedPidAsync(GameServer server)
    {
        SetStatus(server, ServerStatus.Stopping);
        if (server.RunningPid > 0)
        {
            try
            {
                var p = Process.GetProcessById(server.RunningPid);
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
        }
        server.RunningPid = 0;
        if (server.FirewallAutoManage) FirewallService.RemoveRules(server);
        SetStatus(server, ServerStatus.Stopped);
        return Task.CompletedTask;
    }

    public async Task SendCommandAsync(string serverId, string command)
    {
        if (!_running.TryGetValue(serverId, out var inst)) return;
        var plugin = GameRegistry.Get(inst.Server.GameId);

        if (plugin is ILocalConsolePlugin localConsole)
        {
            var (ok, reply) = await localConsole.SendConsoleCommandAsync(inst.Server, command);
            // The server prints its replies itself, so they are only added when WGS cannot see its output.
            if (!ok) InjectLogLine(serverId, $"[WGS] {reply}", ConsoleMessageType.Warning);
            else if (!inst.CapturesOutput)
                InjectLogLine(serverId, reply.Length > 0 ? reply : "[WGS] Command sent, no reply from the server yet.", ConsoleMessageType.Info);
            return;
        }

        // Plugins whose process has no redirected stdin (native console) must route
        // commands through their own REST/RCON mechanism instead.
        if (plugin is IRestCommandPlugin restCmd)
        {
            var (handled, response) = await restCmd.TrySendRestCommandAsync(inst.Server, command);
            if (handled)
            {
                if (!string.IsNullOrEmpty(response))
                {
                    var msg = new ConsoleMessage { Text = response, Type = ConsoleMessageType.Info };
                    inst.AddToLog(msg);
                    LogReceived?.Invoke(serverId, msg);
                }
                return;
            }
        }

        // Rust does not read what is written to its input; commands only reach it over RCON.
        if (plugin is RustPlugin)
        {
            var password = plugin.GetRconPassword(inst.Server);
            using var rcon = new RconService(RconService.ProtocolFor(plugin, inst.Server));
            if (password.Length == 0 || !await rcon.ConnectAsync(RconAddress(inst.Server), plugin.GetRconPort(inst.Server), password))
            {
                InjectLogLine(serverId, "[WGS] The command was not sent: Rust only takes commands over RCON. Check that an RCON password is set in WGS "
                    + "and that the server has finished starting.", ConsoleMessageType.Warning);
                return;
            }
            var answer = await rcon.SendCommandAsync(command);
            if (answer.Length > 0) InjectLogLine(serverId, answer, ConsoleMessageType.Info);
            return;
        }

        if (TypesCommands(plugin) && inst.Process is { } typed)
        {
            var (ok, error) = await ConsoleCtrlHelper.TryTypeLineAsync(typed, command);
            if (!ok) InjectLogLine(serverId, $"[WGS] The command was not sent ({error}).", ConsoleMessageType.Warning);
            return;
        }

        if (HasOwnHiddenConsole(plugin))
        {
            InjectLogLine(serverId, "[WGS] This server does not accept console commands.", ConsoleMessageType.Warning);
            return;
        }

        if (plugin?.UseNativeConsole != true && inst.Process != null)
            await inst.Process.StandardInput.WriteLineAsync(command);
    }

    private static bool HasOwnHiddenConsole(IGamePlugin? plugin) => plugin is IConsoleLogPlugin { OwnHiddenConsole: true };
    private static bool TypesCommands(IGamePlugin? plugin) => plugin is IConsoleLogPlugin { OwnHiddenConsole: true, AcceptsTypedCommands: true };

    public void SendCommand(string serverId, string command)
        => _ = SendCommandAsync(serverId, command);

    public void InjectLogLine(string serverId, string text, ConsoleMessageType type = ConsoleMessageType.System)
    {
        var msg = new ConsoleMessage { Text = text, Type = type };
        if (_running.TryGetValue(serverId, out var inst))
            inst.AddToLog(msg);
        LogReceived?.Invoke(serverId, msg);
    }

    public bool IsRunning(string serverId)
        => _running.TryGetValue(serverId, out var inst) && inst.Process?.HasExited == false;

    public Task KillAsync(GameServer server)
    {
        if (!_running.TryGetValue(server.Id, out var inst)) return KillOrphanedPidAsync(server);
        SetStatus(server, ServerStatus.Stopping);
        inst.DailyRestartCts.Cancel();
        JobObjectService.ReleaseJob(inst.JobHandle);
        _running.TryRemove(server.Id, out _);
        _network.UnregisterServer(server.Id);
        if (server.FirewallAutoManage) FirewallService.RemoveRules(server);
        bool wasAlive;
        try { wasAlive = inst.Process?.HasExited == false; } catch { wasAlive = false; }
        try { inst.Process?.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* process already dead â€” swallow */ }
        server.RunningPid = 0;
        SetStatus(server, ServerStatus.Stopped);
        if (wasAlive) ServerEventLog.Write(server, "Killed", "ended without saving");
        return Task.CompletedTask;
    }

    public void KillAll()
    {
        foreach (var id in _running.Keys.ToList())
        {
            try { _running[id].Process?.Kill(entireProcessTree: true); } catch { }
        }
        _running.Clear();
    }


    private static async Task ApplyWindowStyleAsync(System.Diagnostics.Process proc, int showCmd, int maxAttempts)
    {
        try
        {
            for (int i = 0; i < maxAttempts && !proc.HasExited; i++)
            {
                await Task.Delay(500);
                try
                {
                    proc.Refresh();
                    var hwnd = proc.MainWindowHandle;
                    if (hwnd != IntPtr.Zero) { ShowWindow(hwnd, showCmd); return; }
                }
                catch { return; }
            }
        }
        catch { }
    }

    /// <summary>
    /// Keeps the server's own windows hidden while it runs. Looking only at the main window for its first 15 s missed
    /// servers that open their window after loading the world and show it again later (7 Days to Die's own console
    /// window appeared white and empty on the desktop). Stops once the user has asked to see the window.
    /// </summary>
    private static async Task HideServerWindowsAsync(System.Diagnostics.Process proc, Func<bool> shownByUser)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (!proc.HasExited && !shownByUser())
            {
                await Task.Delay(watch.Elapsed < TimeSpan.FromSeconds(20) ? 500 : 3000);
                if (shownByUser()) return;
                var pid = (uint)proc.Id;
                var found = new List<IntPtr>();
                EnumWindows((hwnd, _) =>
                {
                    if (GetWindowThreadProcessId(hwnd, out var owner) != 0 && owner == pid && IsWindowVisible(hwnd)) found.Add(hwnd);
                    return true;
                }, IntPtr.Zero);
                foreach (var hwnd in found) ShowWindow(hwnd, SW_HIDE);
            }
        }
        catch { }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    private const int SW_HIDE            = 0; // hide window completely
    private const int SW_SHOWMINNOACTIVE = 7; // minimize without stealing focus
    private const int SW_RESTORE         = 9;

    public void ShowWindow(GameServer server)
    {
        if (!_running.TryGetValue(server.Id, out var inst)) return;
        var proc = inst.Process;
        if (proc == null || proc.HasExited) return;
        inst.WindowShownByUser = true;
        try
        {
            var hwnd = proc.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return;
            ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }
        catch { }
    }

    private static readonly (int minutesBefore, string label)[] RestartWarnings =
    [
        (10, "10 minutes"),
        (5,  "5 minutes"),
        (1,  "1 minute"),
    ];

    /// <summary>
    /// Sends a broadcast message to in-game players via the game's console/RCON/REST
    /// broadcast command, if supported. Returns false when it could not be sent; games with no
    /// known way to broadcast (GetBroadcastCommand returns null) are skipped silently.
    /// </summary>
    public async Task<bool> WarnPlayersAsync(GameServer server, string message)
    {
        var plugin = GameRegistry.Get(server.GameId);
        var cmd = plugin?.GetBroadcastCommand(message);
        if (plugin == null || cmd == null || !_running.TryGetValue(server.Id, out var inst)) return false;

        var sent = false;
        // Native-console servers have no redirected stdin and ARK and Rust do not read it, so these can only be reached
        // over RCON. Everything else keeps using the console/REST route.
        if (plugin is ILocalConsolePlugin localConsole)
        {
            sent = (await localConsole.SendConsoleCommandAsync(server, cmd)).Ok;
        }
        else if (plugin is not IRestCommandPlugin && (plugin.UseNativeConsole || plugin is RustPlugin || plugin.EngineFamily == ArkRcon.Family))
        {
            if (plugin.HasRcon && !string.IsNullOrEmpty(plugin.GetRconPassword(server)))
                sent = await TrySendRconCommandAsync(server, plugin, [cmd]);
        }
        else
        {
            try { await SendCommandAsync(server.Id, cmd); sent = true; } catch { }
        }

        var msg = new ConsoleMessage
        {
            Text = sent ? $"[WGS] {message}"
                : $"[WGS] Could not send the in-game message{(plugin is ILocalConsolePlugin ? "" : " (check that RCON is set up)")}: {message}",
            Type = ConsoleMessageType.Warning
        };
        inst.AddToLog(msg);
        LogReceived?.Invoke(server.Id, msg);
        return sent;
    }

    private async Task RunDailyRestartAsync(GameServer server, ServerInstance inst)
    {
        while (_running.TryGetValue(server.Id, out var current) && current == inst && server.DailyRestartEnabled)
        {
            var now = DateTime.Now;
            var target = now.Date + server.DailyRestartTime;
            if (target <= now)
                target = target.AddDays(1);

            try
            {
                foreach (var (minutesBefore, label) in RestartWarnings)
                {
                    var warnAt = target.AddMinutes(-minutesBefore);
                    if (warnAt <= DateTime.Now) continue;
                    await Task.Delay(warnAt - DateTime.Now, inst.DailyRestartCts.Token);
                    if (!_running.TryGetValue(server.Id, out var c1) || c1 != inst || !server.DailyRestartEnabled)
                        return;
                    await WarnPlayersAsync(server, $"Server restarting in {label}");
                }

                var finalDelay = target - DateTime.Now;
                if (finalDelay > TimeSpan.Zero)
                    await Task.Delay(finalDelay, inst.DailyRestartCts.Token);
            }
            catch (TaskCanceledException) { return; }

            if (!_running.TryGetValue(server.Id, out var c) || c != inst || !server.DailyRestartEnabled)
                return;

            var msg = new ConsoleMessage
            {
                Text = $"[WGS] Daily restart triggered at {server.DailyRestartTime:hh\\:mm}",
                Type = ConsoleMessageType.Warning
            };
            inst.AddToLog(msg);
            LogReceived?.Invoke(server.Id, msg);

            if (FullRestartHook != null) await FullRestartHook(server);
            return; // new instance will spawn its own RunDailyRestartAsync
        }
    }

    private void SetStatus(GameServer server, ServerStatus status)
    {
        // Stop/Kill set Stopped explicitly, and the process's own Exited handler also sets
        // Stopped when it fires (race ordering varies) — skip the no-op transition so only
        // one StatusChanged event (and one Discord notification) fires per real change.
        if (server.Status == status) return;
        server.Status = status;
        StatusChanged?.Invoke(server.Id, status);
    }

    private static string? TryFindExecutable(string installPath, string hintExe)
    {
        if (!Directory.Exists(installPath)) return null;

        // 1. exact in root
        var root = Path.Combine(installPath, hintExe);
        if (File.Exists(root)) return root;

        // 2. any *server*.exe or *dedicated*.exe in root
        foreach (var f in Directory.GetFiles(installPath, "*.exe"))
        {
            var n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
            if (n.Contains("server") || n.Contains("dedicated")) return f;
        }

        // 3. recurse one level
        foreach (var dir in Directory.GetDirectories(installPath))
        {
            var sub = Path.Combine(dir, hintExe);
            if (File.Exists(sub)) return sub;
            foreach (var f in Directory.GetFiles(dir, "*.exe"))
            {
                var n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                if (n.Contains("server") || n.Contains("dedicated")) return f;
            }
        }

        // 4. any .exe at all
        var any = Directory.GetFiles(installPath, "*.exe").FirstOrDefault();
        return any;
    }

    private static ConsoleMessageType DetectType(string line)
    {
        var l = line.ToLowerInvariant();
        if (l.Contains("error") || l.Contains("exception") || l.Contains("fatal")) return ConsoleMessageType.Error;
        if (l.Contains("warn")) return ConsoleMessageType.Warning;
        return ConsoleMessageType.Info;
    }
}

