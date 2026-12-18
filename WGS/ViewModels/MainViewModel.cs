using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WGS.Games;
using WGS.Models;
using WGS.Services;
using WGS.Views;

namespace WGS.ViewModels;

public partial class MainViewModel : BaseViewModel
{
    private readonly IServerBackend            _backend;
    private readonly ConfigService             _config;
    private readonly ServerManagerService      _manager;
    private readonly SteamCmdService           _steamCmd;
    private readonly BackupService             _backup;
    private readonly NotificationService       _notifications;
    private readonly PerformanceMonitorService _perfMonitor;
    private readonly TrayService               _tray;
    private readonly SystemMetricsService      _metrics;
    private readonly ModManagerService         _mods;
    private readonly SourceModService          _sourceMod;
    private readonly DiscordBotService         _bot;
    private readonly ConfigEditorService       _configEditor;
    private readonly PlayerStatsService        _playerStats;
    private readonly PerfHistoryService        _perfHistory;
    private readonly SteamWorkshopService      _workshop;
    private readonly WorkshopDbService         _workshopDb;
    private readonly NetworkMonitorService     _network;
    private readonly TemplateService           _templates;
    private readonly UserService               _users;
    private readonly ServerGroupService        _groups;
    private readonly GroupBanListService       _groupBans;
    private readonly ServerHygieneService      _hygiene;
    private readonly ConfigPresetService       _presets;
    private readonly WebApiService             _webApi;
    private readonly ScheduledTaskService      _scheduler;
    private readonly RemoteMachineService      _remoteMachines;
    private readonly CrashPredictionService    _crashPrediction;
    private readonly LogWatcherService         _logWatcher;
    private readonly ServerHealthService       _healthCheck;
    private readonly UPnPService               _upnp;
    private readonly WakeOnDemandService       _wakeOnDemand;
    private readonly System.Timers.Timer       _autoSaveTimer;
    private readonly System.Timers.Timer       _usersRefreshTimer;
    private readonly System.Timers.Timer       _updateCheckTimer;

    public SettingsViewModel Settings { get; }
    public DashboardViewModel Dashboard { get; }
    public ObservableCollection<ServerViewModel>       Servers       { get; } = [];
    public ObservableCollection<MachineViewModel>      RemoteMachines { get; } = [];
    public ObservableCollection<RemoteServerViewModel> RemoteServers  { get; } = [];

    [ObservableProperty] private ServerViewModel?       _selectedServer;
    [ObservableProperty] private RemoteServerViewModel? _selectedRemoteServer;
    [ObservableProperty] private bool _showAddDialog;
    [ObservableProperty] private string _newServerName    = string.Empty;
    [ObservableProperty] private string _newServerInstall = string.Empty;
    [ObservableProperty] private IGamePlugin? _newServerGame;
    [ObservableProperty] private int  _newServerPort      = 7777;
    [ObservableProperty] private int  _newServerQueryPort = 27015;
    [ObservableProperty] private int  _newServerSteamPort = 0;
    [ObservableProperty] private bool _newServerHasSteamPort = false;
    [ObservableProperty] private bool _showSettingsPage;
    [ObservableProperty] private bool _showDashboard;
    [ObservableProperty] private bool _showSupport;
    [ObservableProperty] private bool _showMachines;

    // Computed: show the normal server grid only when no overlay page is open
    public bool ShowServerGrid =>
        !ShowDashboard && !ShowSupport && !ShowMachines && SelectedRemoteServer == null;

    // Computed: show remote server management view
    public bool ShowRemoteDetail =>
        SelectedRemoteServer != null && !ShowDashboard && !ShowSupport && !ShowMachines;

    partial void OnShowDashboardChanged(bool _)
    {
        OnPropertyChanged(nameof(ShowServerGrid));
        OnPropertyChanged(nameof(ShowRemoteDetail));
    }
    partial void OnShowSupportChanged(bool _)
    {
        OnPropertyChanged(nameof(ShowServerGrid));
        OnPropertyChanged(nameof(ShowRemoteDetail));
    }
    partial void OnShowMachinesChanged(bool _)
    {
        OnPropertyChanged(nameof(ShowServerGrid));
        OnPropertyChanged(nameof(ShowRemoteDetail));
    }
    partial void OnSelectedRemoteServerChanged(RemoteServerViewModel? _)
    {
        OnPropertyChanged(nameof(ShowServerGrid));
        OnPropertyChanged(nameof(ShowRemoteDetail));
    }
    [ObservableProperty] private string _sortMode = "name-asc";

    // ── Update checker ────────────────────────────────────────────────────────
    [ObservableProperty] private bool   _updateAvailable;
    [ObservableProperty] private string _latestVersion  = string.Empty;
    [ObservableProperty] private string _updateDownloadUrl = string.Empty;
    [ObservableProperty] private bool   _updateDownloading;
    [ObservableProperty] private string _updateStatusText = string.Empty;

    public bool HasRunningServers => Servers.Any(s => s.IsRunning);
    public bool CanInstallUpdate  => UpdateAvailable && !UpdateDownloading && !HasRunningServers;

    partial void OnUpdateAvailableChanged(bool value)   => OnPropertyChanged(nameof(CanInstallUpdate));
    partial void OnUpdateDownloadingChanged(bool value) => OnPropertyChanged(nameof(CanInstallUpdate));

    // ── Batch operations ──────────────────────────────────────────────────────
    [ObservableProperty] private bool _batchMode;
    public int BatchSelectedCount => Servers.Count(s => s.IsBatchSelected);

    partial void OnBatchModeChanged(bool value)
    {
        if (!value)
            foreach (var s in Servers) s.IsBatchSelected = false;
        OnPropertyChanged(nameof(BatchSelectedCount));
    }

    // ── Add Machine dialog fields ─────────────────────────────────────────────
    [ObservableProperty] private string _newMachineName  = string.Empty;
    [ObservableProperty] private string _newMachineUrl   = string.Empty;
    [ObservableProperty] private string _newMachineToken = string.Empty;

    // ── User Management ───────────────────────────────────────────────────────
    [ObservableProperty] private string _newUserName = string.Empty;
    [ObservableProperty] private string _newUserRole = "Viewer";
    public List<Services.WgsUser> Users => _users.GetAll();

    public string[] SortModes { get; } = ["name-asc", "name-desc", "game-asc", "status"];

    public IEnumerable<ServerViewModel> SortedServers => SortMode switch
    {
        "name-desc"  => Servers.OrderByDescending(s => s.Server.DisplayName),
        "game-asc"   => Servers.OrderBy(s => s.Server.GameId),
        "status"     => Servers.OrderByDescending(s => (int)s.Server.Status),
        _            => Servers.OrderBy(s => s.Server.DisplayName),
    };

    public IEnumerable<RemoteServerViewModel> SortedRemoteServers => SortMode switch
    {
        "name-desc"  => RemoteServers.OrderByDescending(s => s.DisplayName),
        "game-asc"   => RemoteServers.OrderBy(s => s.GameId),
        "status"     => RemoteServers.OrderByDescending(s => RemoteStatusRank(s.Status)),
        _            => RemoteServers.OrderBy(s => s.DisplayName),
    };

    private static int RemoteStatusRank(string status)
        => Enum.TryParse<ServerStatus>(status, out var s) ? (int)s : -1;

    public IEnumerable<IGamePlugin> AvailableGames => GameRegistry.All.OrderBy(g => g.GameName);

    public int TotalServers  => Servers.Count;
    public int RunningCount  => Servers.Count(s => s.Server.Status == ServerStatus.Running);
    public int StoppedCount  => Servers.Count(s => s.Server.Status == ServerStatus.Stopped);

    public MainViewModel(IServerBackend backend, ConfigService config, ServerManagerService manager, SteamCmdService steamCmd,
        BackupService backup, NotificationService notifications, PerformanceMonitorService perfMonitor,
        TrayService tray, SettingsViewModel settings, SystemMetricsService metrics,
        ModManagerService mods, SourceModService sourceMod, DiscordBotService bot,
        ConfigEditorService configEditor, PlayerStatsService playerStats, PerfHistoryService perfHistory,
        SteamWorkshopService workshop, WorkshopDbService workshopDb,
        NetworkMonitorService network, TemplateService templates, UserService users,
        ServerGroupService groups, WebApiService webApi, ScheduledTaskService scheduler,
        RemoteMachineService remoteMachines, CrashPredictionService crashPrediction,
        UPnPService upnp, WakeOnDemandService wakeOnDemand, GroupBanListService groupBans,
        ServerHygieneService hygiene, ConfigPresetService presets, LogWatcherService logWatcher,
        ServerHealthService healthCheck)
    {
        _groupBans = groupBans;
        _hygiene   = hygiene;
        _presets   = presets;
        _backend         = backend;
        _config          = config;
        _sortMode        = config.SortMode; // restore last-used sort order without triggering a save
        _manager         = manager;
        _steamCmd        = steamCmd;
        _backup          = backup;
        _notifications   = notifications;
        _perfMonitor     = perfMonitor;
        _tray            = tray;
        _metrics         = metrics;
        _mods            = mods;
        _sourceMod       = sourceMod;
        _bot             = bot;
        _configEditor    = configEditor;
        _playerStats     = playerStats;
        _perfHistory     = perfHistory;
        _workshop        = workshop;
        _network         = network;
        _templates       = templates;
        _users           = users;
        _workshopDb      = workshopDb;
        _groups          = groups;
        _webApi          = webApi;
        _scheduler       = scheduler;
        _remoteMachines  = remoteMachines;
        _crashPrediction = crashPrediction;
        _logWatcher      = logWatcher;
        _healthCheck     = healthCheck;
        _upnp            = upnp;
        _wakeOnDemand    = wakeOnDemand;
        Settings         = settings;
        Dashboard        = new DashboardViewModel(metrics, network, Servers);

        manager.PortsReassigned += srv => Save();
        manager.RconPasswordGenerated += srv => Save();

        manager.StatusChanged += (id, status) =>
        {
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
            {
                OnPropertyChanged(nameof(RunningCount));
                OnPropertyChanged(nameof(StoppedCount));
                OnPropertyChanged(nameof(HasRunningServers));
                OnPropertyChanged(nameof(CanInstallUpdate));
                _tray.SetStatus(RunningCount, TotalServers);
            });

            var server = Servers.FirstOrDefault(v => v.Server.Id == id)?.Server;
            if (server != null)
            {
                if (status == ServerStatus.Running)
                {
                    if (_config.EnableUPnP) _ = _upnp.AddPortsForServerAsync(server);
                    _crashPrediction.RegisterServerStart(id);
                    _wakeOnDemand.Disarm(id);
                    _wakeOnDemand.ArmIdleShutdown(server);
                }
                else if (status is ServerStatus.Stopped or ServerStatus.Error)
                {
                    if (_config.EnableUPnP) _ = _upnp.RemovePortsForServerAsync(server);
                    _wakeOnDemand.DisarmIdleShutdown(id);
                    _wakeOnDemand.Arm(server);
                }
            }
        };

        Servers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(SortedServers));
        RemoteServers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(SortedRemoteServers));
        LoadServers();
        if (_config.UsesServiceBackend)
        {
            // The service owns the processes and runs the schedule; this window only mirrors and controls them.
            _scheduler.PauseSchedule();
            _serviceStateTimer = new System.Timers.Timer(2000) { AutoReset = true };
            _serviceStateTimer.Elapsed += async (_, _) => await PollServiceStatesAsync();
            _serviceStateTimer.Start();
            _ = PollServiceStatesAsync();
        }
        _ = CheckForUpdateAsync();

        // Re-check for updates periodically — the startup-only check meant anyone leaving
        // WGS running for days never saw the "update available" badge until next restart.
        _updateCheckTimer = new System.Timers.Timer(TimeSpan.FromHours(4).TotalMilliseconds) { AutoReset = true };
        _updateCheckTimer.Elapsed += async (_, _) => await CheckForUpdateAsync();
        _updateCheckTimer.Start();

        // Auto-save server settings periodically so changes survive app restart
        // without requiring the user to press the Save button.
        _autoSaveTimer = new System.Timers.Timer(5000) { AutoReset = true };
        _autoSaveTimer.Elapsed += (_, _) => Save();
        _autoSaveTimer.Start();

        // Users.get re-queries the DB fresh every time, but nothing tells WPF to re-read it —
        // OnPropertyChanged(nameof(Users)) previously only fired from this VM's own user-admin
        // commands (regenerate token, toggle enabled, etc.), so a login that happened through
        // the Web API (its own HTTP thread, invisible to this class) saved last_login correctly
        // but the Settings page never showed it without an unrelated action forcing a refresh
        // (reported by Gramidar, Discord, 14.9.2026 — looked like last_login silently not saving
        // at all, but it was a stale binding, not a missing DB write).
        _usersRefreshTimer = new System.Timers.Timer(15000) { AutoReset = true };
        _usersRefreshTimer.Elapsed += (_, _) => WpfApplication.Current?.Dispatcher?.Invoke(RefreshUsers);
        _usersRefreshTimer.Start();

        if (!_config.UsesServiceBackend) _healthCheck.StartMonitoring(); // the service runs its own health monitoring

        // Wire up Discord bot callbacks — same Dispatcher fix as WebAPI
        _bot.GetServers    = () => Servers.Select(v => v.Server);
        _bot.StartServer   = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.StartCommand.ExecuteAsync(null)        : Task.CompletedTask; });
        _bot.StopServer    = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.StopCommand.ExecuteAsync(null)         : Task.CompletedTask; });
        _bot.RestartServer = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.RestartCommand.ExecuteAsync(null)      : Task.CompletedTask; });
        _bot.UpdateServer  = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.UpdateCommand.ExecuteAsync(null)       : Task.CompletedTask; });
        _bot.BackupServer  = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.CreateBackupCommand.ExecuteAsync(null) : Task.CompletedTask; });
        _bot.SendCmd       = async (id, cmd) => { if (_config.UsesServiceBackend) await _backend.SendConsoleCommandAsync(id, cmd); else await manager.SendCommandAsync(id, cmd); };

        // Daily Restart (Settings checkbox) runs from ServerManagerService's own background delay
        // chain, not the UI thread — needs DispatchCommandAwaited (declared below, local functions
        // are visible throughout the method regardless of declaration order) so the restart is
        // actually finished before this call returns, not just dispatched. Routes through
        // RestartCommand so it honors BackupOnShutdown/BackupOnStart/UpdateOnStart instead of the
        // bare stop/start it used to do (reported by Shmightworks, Discord, 22.9.2026).
        manager.FullRestartHook = server => DispatchCommandAwaited(() => { var vm = FindServer(server.Id); return vm != null ? vm.RestartCommand.ExecuteAsync(null) : Task.CompletedTask; });
        // Crash-loop auto-restart only needs the "start" half — see StartOnlyHook's doc comment.
        manager.StartOnlyHook  = server => DispatchCommandAwaited(() => { var vm = FindServer(server.Id); return vm != null ? vm.StartCommand.ExecuteAsync(null)   : Task.CompletedTask; });

        // Start bot if already configured
        _bot.ApplySettings(notifications.Settings);

        // Wire Scheduled Task callbacks. Must use DispatchCommandAwaited, not DispatchCommand — the
        // scheduler's per-server task ordering (Stop must actually finish before Backup/Update/Start
        // run) and a scheduled Wipe (must not start deleting files until Stop has truly finished)
        // both depend on these Tasks only completing once the real work is done, not once it's just
        // been dispatched onto the UI thread.
        _scheduler.GetServers    = () => Servers.Select(v => v.Server);
        _scheduler.UpdateServer  = id => DispatchCommandAwaited(() => { var vm = FindServer(id); return vm != null ? vm.UpdateCommand.ExecuteAsync(null)  : Task.CompletedTask; });
        _scheduler.StartServer   = id => DispatchCommandAwaited(() => { var vm = FindServer(id); return vm != null ? vm.StartCommand.ExecuteAsync(null)   : Task.CompletedTask; });
        _scheduler.StopServer    = id => DispatchCommandAwaited(() => { var vm = FindServer(id); return vm != null ? vm.StopCommand.ExecuteAsync(null)    : Task.CompletedTask; });
        _scheduler.RestartServer = id => DispatchCommandAwaited(() => { var vm = FindServer(id); return vm != null ? vm.RestartCommand.ExecuteAsync(null) : Task.CompletedTask; });

        // Backup/Restart/Stop scheduled tasks can create a backup behind the scenes (the task
        // itself, or BackupOnShutdown) — refresh the Backups tab if that server is open so the
        // new file shows up without the user having to trigger something else first.
        _scheduler.TaskExecuted += (task, _) =>
        {
            if (task.Action is not (ScheduledActionType.Backup or ScheduledActionType.Restart or ScheduledActionType.Stop)) return;
            var vm = FindServer(task.ServerId);
            if (vm == null) return;
            WpfApplication.Current?.Dispatcher?.Invoke(vm.RefreshBackups);
        };

        // Same idea for idle-shutdown backups, which bypass the scheduler entirely
        _wakeOnDemand.ServerBackedUp += id =>
        {
            var vm = FindServer(id);
            if (vm == null) return;
            WpfApplication.Current?.Dispatcher?.Invoke(vm.RefreshBackups);
        };

        // Wire Web API callbacks
        _webApi.GetServers    = () => Servers.Select(v => v.Server);
        _webApi.GetTickRate   = s => _backend.GetTickRateAsync(s);
        // AsyncRelayCommand.ExecuteAsync monitors task completion and calls
        // ButtonBase.UpdateCanExecute() — a DependencyProperty access that requires the
        // UI thread. Always dispatch through the Dispatcher so WPF never sees a
        // cross-thread call, regardless of which thread the HTTP handler runs on.
        // Fire-and-forget (return Task.CompletedTask immediately) so the HTTP response
        // is not held open for the full duration of long operations like restart.
        static Task DispatchCommand(Func<Task> action)
        {
            WpfApplication.Current?.Dispatcher?.InvokeAsync(async () =>
            {
                try { await action(); } catch { }
            });
            return Task.CompletedTask;
        }
        // Same UI-thread marshaling as DispatchCommand above, but the returned Task only completes
        // once the dispatched command actually finishes, instead of firing-and-forgetting. Needed
        // wherever a caller depends on the operation having truly completed before it continues —
        // ScheduledTaskService's per-server sequential task ordering (Stop must actually finish
        // before Backup/Update/Start run, not just have been dispatched) and the daily-restart/
        // crash-restart hooks both need this; DispatchCommand's fire-and-forget would silently
        // break that ordering guarantee (caught while fixing the Scheduled-tab stacking-order bug,
        // Shmightworks, Discord, 22.9.2026, before it ever shipped).
        static Task DispatchCommandAwaited(Func<Task> action)
        {
            var tcs = new TaskCompletionSource();
            WpfApplication.Current?.Dispatcher?.InvokeAsync(async () =>
            {
                try { await action(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }
        _webApi.StartServer   = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.StartCommand.ExecuteAsync(null)         : Task.CompletedTask; });
        _webApi.StopServer    = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.StopCommand.ExecuteAsync(null)          : Task.CompletedTask; });
        _webApi.RestartServer = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.RestartCommand.ExecuteAsync(null)       : Task.CompletedTask; });
        _webApi.UpdateServer  = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.UpdateCommand.ExecuteAsync(null)        : Task.CompletedTask; });
        // From the dashboard / API: no confirmation dialog (the caller already chose Validate).
        _webApi.ValidateServer = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.RunValidateAsync()                    : Task.CompletedTask; });
        _webApi.BackupServer  = id => DispatchCommand(() => { var vm = FindServer(id); return vm != null ? vm.CreateBackupCommand.ExecuteAsync(null)  : Task.CompletedTask; });
        _webApi.SendCmd       = async (id, cmd) => { if (_config.UsesServiceBackend) await _backend.SendConsoleCommandAsync(id, cmd); else await manager.SendCommandAsync(id, cmd); };
        _webApi.GetMetrics    = () => metrics.Current;
        _webApi.GetNetwork    = () => (network.CurrentBytesInPerSec, network.CurrentBytesOutPerSec);
        _webApi.GetLog = (id, offset) =>
        {
            if (_config.UsesServiceBackend)
            {
                try { return _backend.GetLogAsync(id, offset).GetAwaiter().GetResult(); }
                catch { return ([], [], offset); }
            }
            var inst = manager.GetInstance(id);
            if (inst == null) return ([], [], offset);
            var (slice, next) = inst.GetLogSince(offset);
            return (
                slice.Select(m => m.Text).ToList(),
                slice.Select(m => m.Type.ToString()).ToList(),
                next
            );
        };
        _webApi.Users     = users;
        _webApi.GetUptime = id => _config.UsesServiceBackend
            ? (FindServer(id) is { IsRunning: true } svm && svm.UptimeText != "--:--:--" ? svm.UptimeText : null)
            : manager.GetInstance(id)?.Uptime is TimeSpan t && t > TimeSpan.Zero
            ? $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}"
            : null;
        _webApi.GetOnlinePlayers = id =>
            FindServer(id)?.OnlinePlayers ?? [];
        _webApi.GetPerfSamples = (id, minutes) =>
        {
            var cutoff = DateTime.Now.AddMinutes(-minutes);
            return _perfHistory.Get(id).Where(s => s.Time >= cutoff)
                .Select(s => (s.Time, s.Cpu, s.MemMb));
        };
        _webApi.GetBackups = id =>
        {
            GameServer? srv = null;
            WpfApplication.Current?.Dispatcher?.Invoke(() => { srv = FindServer(id)?.Server; });
            if (srv == null) return [];
            return _backup.GetBackupsForServer(srv)
                .Select(b => (
                    fileName:  System.IO.Path.GetFileName(b.FilePath),
                    sizeText:  b.SizeText,
                    createdAt: b.CreatedAt));
        };
        _webApi.RestoreBackup = async (id, fileName) =>
        {
            GameServer? srv = null;
            WpfApplication.Current?.Dispatcher?.Invoke(() => { srv = FindServer(id)?.Server; });
            if (srv == null) return "Server not found";
            var dir      = System.IO.Path.GetFullPath(System.IO.Path.Combine(_backup.BackupRoot, id));
            var zipPath  = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, fileName));
            // Ensure the resolved path is strictly within the server backup directory
            if (!zipPath.StartsWith(dir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return "Invalid backup path";
            if (!System.IO.File.Exists(zipPath)) return "Backup file not found";
            try { await _backup.RestoreBackupAsync(srv, zipPath); return null; }
            catch (Exception ex) { return ex.Message; }
        };

        _webApi.SaveNote = async (id, notes) =>
        {
            GameServer? srv = null;
            List<GameServer>? all = null;
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
            {
                srv = FindServer(id)?.Server;
                if (srv != null) { srv.Notes = notes; all = Servers.Select(v => v.Server).ToList(); }
            });
            if (srv == null) return "Server not found";
            await Task.Run(() => _config.SaveServers(all!));
            return null;
        };

        _webApi.GetScheduledTasks = () => _scheduler.Tasks;

        _webApi.RunScheduledTask = async (taskId) =>
        {
            var task = _scheduler.Tasks.FirstOrDefault(t => t.Id == taskId);
            if (task == null) return "Task not found";
            await _scheduler.ExecuteNowAsync(taskId);
            return null;
        };

        _webApi.GetFullLog = id =>
        {
            List<string>? lines = null;
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
            {
                var vm = FindServer(id);
                lines = vm?.Log.Select(m => $"[{m.FormattedTime}] {m.Text}").ToList();
            });
            return lines ?? [];
        };

        // Wire RemoteMachineService
        foreach (var machine in _remoteMachines.Machines)
            RemoteMachines.Add(new MachineViewModel(machine, _remoteMachines));

        _remoteMachines.MachineUpdated += OnMachineUpdated;
        _remoteMachines.MachinesChanged += OnMachinesChanged;

        // Wire CrashPredictionService — snapshot on UI thread so background thread gets a safe copy
        _crashPrediction.GetRunningServers = () =>
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
                Servers.Where(v => v.Server.Status == ServerStatus.Running)
                       .Select(v => (v.Server.Id, v.Server.DisplayName, v.Server.CurrentPlayers))
                       .ToList()
                       .AsEnumerable()
            ) ?? [];
        _crashPrediction.PredictionRaised += OnCrashPrediction;
        manager.LogReceived += (id, msg) =>
        {
            var server = WpfApplication.Current?.Dispatcher?.Invoke(() =>
                Servers.FirstOrDefault(v => v.Server.Id == id)?.Server);
            if (server != null)
            {
                _crashPrediction.CheckLogLine(id, server.DisplayName, msg.Text);
                _logWatcher.CheckLine(server, msg.Text);
            }
        };
    }

    private void OnMachineUpdated(string machineId, List<Services.RemoteServerInfo> servers)
    {
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            var machineVm = RemoteMachines.FirstOrDefault(m => m.Definition.Id == machineId);
            if (machineVm != null)
            {
                machineVm.IsOnline = servers.Count > 0 || _remoteMachines.IsOnline(machineId);
                machineVm.UpdateServers(servers);
            }

            // Sync RemoteServers sidebar list
            var machineDef = _remoteMachines.Machines.FirstOrDefault(m => m.Id == machineId);
            if (machineDef == null) return;

            foreach (var info in servers)
            {
                var existing = RemoteServers.FirstOrDefault(r => r.ServerId == info.Id && r.MachineName == machineDef.Name);
                if (existing != null)
                    existing.UpdateInfo(info);
                else
                    RemoteServers.Add(new RemoteServerViewModel(machineId, machineDef.Name, info, _remoteMachines));
            }
            // Remove servers that disappeared
            var ids = servers.Select(s => s.Id).ToHashSet();
            foreach (var gone in RemoteServers.Where(r => r.MachineName == machineDef.Name && !ids.Contains(r.ServerId)).ToList())
            {
                if (SelectedRemoteServer == gone) { gone.StopPolling(); SelectedRemoteServer = null; }
                gone.Dispose();
                RemoteServers.Remove(gone);
            }
        });
    }

    private void OnMachinesChanged()
    {
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            RemoteMachines.Clear();
            foreach (var machine in _remoteMachines.Machines)
                RemoteMachines.Add(new MachineViewModel(machine, _remoteMachines));

            // Clear remote servers that belong to removed machines
            var machineNames = _remoteMachines.Machines.Select(m => m.Name).ToHashSet();
            foreach (var gone in RemoteServers.Where(r => !machineNames.Contains(r.MachineName)).ToList())
            {
                if (SelectedRemoteServer == gone) { gone.StopPolling(); SelectedRemoteServer = null; }
                gone.Dispose();
                RemoteServers.Remove(gone);
            }
        });
    }

    private void OnCrashPrediction(string serverId, Services.CrashPrediction pred)
    {
        // FindServer accesses Servers collection — must run on UI thread
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            FindServer(serverId)?.AppendConsoleWarning(
                $"[WGS PREDICTION] {pred.Reason} (Severity {pred.Severity})");
        });

        // NotifyAsync is fire-and-forget, safe to call from any thread
        if (Settings.CrashPredictionDiscord)
        {
            var color = pred.Severity >= 2 ? "#F85149" : "#D29922";
            _ = _notifications.NotifyAsync(
                $"⚠ Crash predicted: {pred.ServerName}",
                $"{pred.Reason}\nSeverity: {(pred.Severity >= 2 ? "Critical" : "Warning")}",
                color);
        }
    }

    private void LoadServers()
    {
        int num = 1;
        _config.BackupWgsConfigDaily();   // once a day: server list, settings, dashboard users
        foreach (var srv in _config.LoadServers())
        {
            srv.Status = ServerStatus.Stopped;
            // In service mode the service owns the processes: don't reattach, arm Wake on Demand or auto-start here
            // (that started a second copy / killed the one the service runs). The service handles Auto-start itself.
            var serviceMode = _config.UsesServiceBackend;
            bool reattached = !serviceMode && _manager.TryReattach(srv);
            var vm = MakeVm(srv);
            vm.ServerNumber = num++;
            Servers.Add(vm);
            if (serviceMode) continue;
            if (!reattached && srv.WakeOnDemand)
                _wakeOnDemand.Arm(srv);
            if (srv.AutoStart && !reattached)
                _ = WpfApplication.Current?.Dispatcher?.InvokeAsync(() => vm.StartCommand.ExecuteAsync(null))
                        .Task.ContinueWith(t => Console.WriteLine($"[WGS] AutoStart failed for {srv.DisplayName}: {t.Exception?.InnerException?.Message}"),
                            TaskContinuationOptions.OnlyOnFaulted);
        }
        SelectedServer = Servers.FirstOrDefault();
        RefreshCounts();
        _tray.SetStatus(RunningCount, TotalServers);

        // servers.json could not be read: say so once the window is up, instead of silently showing an empty list.
        if (_config.LoadWarning is { } warning)
            _ = WpfApplication.Current?.Dispatcher?.BeginInvoke(() =>
                System.Windows.MessageBox.Show(warning, "WGS - server list", System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private ServerViewModel? FindServer(string id) => Servers.FirstOrDefault(v => v.Server.Id == id);

    [RelayCommand]
    private void ToggleBatchMode() => BatchMode = !BatchMode;

    [RelayCommand]
    private void BatchSelectAll()
    {
        foreach (var s in Servers) s.IsBatchSelected = true;
        OnPropertyChanged(nameof(BatchSelectedCount));
    }

    [RelayCommand]
    private void BatchClearSelection()
    {
        foreach (var s in Servers) s.IsBatchSelected = false;
        OnPropertyChanged(nameof(BatchSelectedCount));
    }

    [RelayCommand]
    private async Task BatchStartAsync()
    {
        var targets = Servers.Where(s => s.IsBatchSelected && s.CanStart).ToList();
        foreach (var vm in targets)
            await vm.StartCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task BatchStopAsync()
    {
        var targets = Servers.Where(s => s.IsBatchSelected && s.CanStop).ToList();
        foreach (var vm in targets)
            await vm.StopCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task BatchRestartAsync()
    {
        var targets = Servers.Where(s => s.IsBatchSelected && s.IsRunning).ToList();
        foreach (var vm in targets)
            await vm.RestartCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task BatchBackupAsync()
    {
        var targets = Servers.Where(s => s.IsBatchSelected).ToList();
        foreach (var vm in targets)
            await vm.CreateBackupCommand.ExecuteAsync(null);
    }

    private async Task CheckForUpdateAsync()
    {
        var (hasUpdate, latest, url) = await Services.UpdateCheckerService.CheckAsync();
        if (!hasUpdate) return;

        var isNewlyDetected = !UpdateAvailable || LatestVersion != latest;
        UpdateAvailable   = true;
        LatestVersion     = latest;
        UpdateDownloadUrl = url;

        // Only notify once per newly-seen version — the periodic re-check would otherwise
        // spam the same "update available" message every 4 hours.
        if (isNewlyDetected)
        {
            try
            {
                await _notifications.NotifyWgsUpdateAvailableAsync(latest);
            }
            catch { }
        }
    }

    [ObservableProperty] private string _wgsUpdateCheckResult = string.Empty;

    /// <summary>Manual "check now" for whoever is sitting at the admin PC — the automatic check
    /// only runs on startup and every 4 hours, which can feel slow when you know a fix just shipped.</summary>
    [RelayCommand]
    private async Task CheckForWgsUpdateNowAsync()
    {
        WgsUpdateCheckResult = "Checking...";
        var (hasUpdate, latest, url) = await Services.UpdateCheckerService.CheckAsync();
        if (hasUpdate)
        {
            UpdateAvailable      = true;
            LatestVersion        = latest;
            UpdateDownloadUrl    = url;
            WgsUpdateCheckResult = $"⬆️ {latest} is available — click the badge in the title bar to update";
        }
        else
        {
            WgsUpdateCheckResult = "✅ You're on the latest version";
        }
    }

    [RelayCommand]
    private async Task PerformUpdateAsync()
    {
        // Count running servers
        var running = Servers.Where(s => s.IsRunning).ToList();

        // Warn if this update requires a newer .NET runtime than currently running
        if (Environment.Version.Major < 10)
        {
            var dotnetWarning = System.Windows.MessageBox.Show(
                $"WGS {LatestVersion} requires .NET 10 Desktop Runtime, but you are currently running .NET {Environment.Version.Major}.\n\n" +
                "You must install .NET 10 Desktop Runtime before updating, otherwise WGS will not start after the update.\n\n" +
                "Download it now from:\nhttps://dotnet.microsoft.com/download/dotnet/10.0\n\n" +
                "Install .NET 10 Desktop Runtime (Windows x64), then come back and update.\n\n" +
                "Do you want to open the download page now?",
                "⚠️ .NET 10 Required",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);

            if (dotnetWarning == System.Windows.MessageBoxResult.Yes)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "https://dotnet.microsoft.com/download/dotnet/10.0") { UseShellExecute = true }); }
                catch { }
            }
            return;
        }

        // Build confirmation message
        string msg = running.Count > 0
            ? $"WGS will update to {LatestVersion}.\n\n" +
              $"{running.Count} server{(running.Count == 1 ? "" : "s")} currently running will keep running during the update — WGS will reattach to them automatically after restart.\n\n" +
              "WGS will restart automatically after the update."
            : $"WGS will update to {LatestVersion} and restart automatically.";

        var result = System.Windows.MessageBox.Show(
            msg,
            "Update WGS",
            System.Windows.MessageBoxButton.OKCancel,
            System.Windows.MessageBoxImage.Information);

        if (result != System.Windows.MessageBoxResult.OK) return;

        UpdateDownloading = true;
        UpdateStatusText  = "Downloading update...";

        // Download and prepare update
        var progress = new Progress<(int pct, string msg)>(x =>
        {
            System.Windows.Application.Current?.Dispatcher?.Invoke(
                () => UpdateStatusText = $"[{x.pct}%] {x.msg}");
        });

        var ok = await Services.SelfUpdateService.DownloadAndPrepareAsync(
            UpdateDownloadUrl, progress);

        if (!ok)
        {
            UpdateDownloading = false;
            UpdateStatusText  = string.Empty;
            System.Windows.MessageBox.Show(
                "Download failed. Opening GitHub releases page instead.",
                "Update failed",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Services.UpdateCheckerService.ReleasesUrl) { UseShellExecute = true }); }
            catch { }
            return;
        }

        App.IsRestartingForUpdate = true;
        bool launched = Services.SelfUpdateService.ApplyAndRestart();
        if (!launched)
        {
            UpdateDownloading = false;
            UpdateStatusText  = string.Empty;
            System.Windows.MessageBox.Show(
                "Could not start the update process. Please update manually from GitHub.",
                "Update failed",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Services.UpdateCheckerService.ReleasesUrl) { UseShellExecute = true }); }
            catch { }
        }
    }

    private ServerViewModel MakeVm(GameServer srv)
    {
        var vm = new ServerViewModel(srv, _backend, _manager, _steamCmd, _backup, _notifications, _perfMonitor, _config, _mods,
               _sourceMod, _configEditor, _playerStats, _perfHistory, _workshop, _workshopDb, _templates, _scheduler,
               _network, _groupBans, _hygiene, _presets, _wakeOnDemand);
        vm.BatchSelectionChanged = () => OnPropertyChanged(nameof(BatchSelectedCount));
        return vm;
    }

    [RelayCommand]
    private void OpenAddDialog()
    {
        NewServerName    = string.Empty;
        NewServerGame    = AvailableGames.FirstOrDefault();
        // ports are set by OnNewServerGameChanged above
        ShowAddDialog    = true;

        if (!_config.HasSeenNewGamesNotice)
        {
            var dlg = new Views.NewGamesNoticeDialog { Owner = System.Windows.Application.Current.MainWindow };
            dlg.ShowDialog();
            if (dlg.DontShowAgain)
            {
                _config.HasSeenNewGamesNotice = true;
                _config.Save();
            }
        }
    }

    partial void OnSelectedServerChanged(ServerViewModel? value)
    {
        if (value != null)
        {
            ShowDashboard      = false;
            ShowSupport        = false;
            ShowMachines       = false;
            ShowSettingsPage   = false;
            SelectedRemoteServer?.StopPolling();
            SelectedRemoteServer = null;
        }
    }

    partial void OnSelectedRemoteServerChanged(RemoteServerViewModel? oldValue, RemoteServerViewModel? newValue)
    {
        oldValue?.StopPolling();
        if (newValue != null)
        {
            SelectedServer   = null;
            ShowDashboard    = false;
            ShowSupport      = false;
            ShowMachines     = false;
            ShowSettingsPage = false;
            newValue.StartPolling();
        }
    }
    partial void OnSortModeChanged(string value)
    {
        OnPropertyChanged(nameof(SortedServers));
        OnPropertyChanged(nameof(SortedRemoteServers));
        _config.SortMode = value;
        _config.Save();
    }
    partial void OnNewServerGameChanged(IGamePlugin? value)
    {
        UpdateInstallPath();
        if (value == null) return;
        // Auto-assign free ports, incrementing by 1 until no conflict
        var (gp, qp, sp) = AllocatePorts(value.DefaultPort, value.DefaultQueryPort, value.DefaultSteamPort);
        NewServerPort         = gp;
        NewServerQueryPort    = qp;
        NewServerSteamPort    = sp;
        NewServerHasSteamPort = value.DefaultSteamPort > 0;
    }
    partial void OnNewServerNameChanged(string value)      => UpdateInstallPath();

    private void UpdateInstallPath()
    {
        if (NewServerGame == null) return;
        var baseName = string.IsNullOrWhiteSpace(NewServerName)
            ? NewServerGame.GameId
            : string.Join("_", NewServerName.Split(System.IO.Path.GetInvalidFileNameChars()));
        // Install directly next to where the .exe will live — one folder per server
        NewServerInstall = System.IO.Path.Combine(
            _config.DefaultInstallRoot,
            NewServerGame.GameId,
            baseName);
    }

    [RelayCommand]
    private void CloseAddDialog() => ShowAddDialog = false;

    /// <summary>Server folders that exist but are not in the list. Looks in the default install folder, in the install
    /// folders of earlier copies of the list, and in a folder the user picks.</summary>
    private List<(string Dir, IGamePlugin Plugin)> FindUnlistedServerFolders(string? extraRoot)
    {
        var found = new List<(string, IGamePlugin)>();
        void AddDir(string dir, IGamePlugin plugin)
        {
            if (!System.IO.Directory.Exists(dir)) return;
            if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any()) return;
            if (Servers.Any(v => ConfigService.SamePath(v.Server.InstallPath, dir))) return;
            if (found.Any(f => ConfigService.SamePath(f.Item1, dir))) return;
            found.Add((dir, plugin));
        }
        void Scan(string root)
        {
            if (!System.IO.Directory.Exists(root)) return;
            var self = GameRegistry.Get(System.IO.Path.GetFileName(root.TrimEnd('\\', '/')));
            var parent = GameRegistry.Get(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(root.TrimEnd('\\', '/')) ?? ""));
            if (self != null) { foreach (var d in System.IO.Directory.GetDirectories(root)) AddDir(d, self); return; }
            if (parent != null) { AddDir(root, parent); return; }
            foreach (var g in System.IO.Directory.GetDirectories(root))
                if (GameRegistry.Get(System.IO.Path.GetFileName(g)) is { } plugin)
                    foreach (var d in System.IO.Directory.GetDirectories(g)) AddDir(d, plugin);
        }
        try { Scan(_config.DefaultInstallRoot); } catch { }
        foreach (var s in _config.KnownEarlierServers())
            if (GameRegistry.Get(s.GameId) is { } p) AddDir(s.InstallPath, p);
        if (!string.IsNullOrEmpty(extraRoot)) try { Scan(extraRoot); } catch { }
        return found;
    }

    [RelayCommand]
    private void FindServersInFolders()
    {
        string? extra = null;
        var found = FindUnlistedServerFolders(null);
        if (found.Count == 0)
        {
            var ask = System.Windows.MessageBox.Show(
                "WGS found no server folders that are missing from the list in its own install folder or in its earlier copies of the list.\n\n" +
                "Do you want to pick another folder to look in? Pick the folder that holds the game folders, a game folder, or one server folder.",
                "Find servers in folders", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            if (ask != System.Windows.MessageBoxResult.Yes) return;
            using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "Select the folder to look for servers in", UseDescriptionForTitle = true };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            extra = dlg.SelectedPath;
            found = FindUnlistedServerFolders(extra);
            if (found.Count == 0)
            {
                System.Windows.MessageBox.Show("No server folders that are missing from the list were found there.", "Find servers in folders",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }
        }

        var earlier = _config.KnownEarlierServers();
        var lines = found.Select(f =>
            $"  {f.Plugin.GameName}: {f.Dir}" + (earlier.Any(e => ConfigService.SamePath(e.InstallPath, f.Dir)) ? "  (settings from an earlier copy)" : "  (default settings)"));
        var confirm = System.Windows.MessageBox.Show(
            $"WGS found {found.Count} server folder(s) that are not in the list:\n\n{string.Join("\n", lines)}\n\n" +
            "Add them to the list? Servers with an earlier copy get their own settings back; the others get the game's default settings and free ports, " +
            "so check the name, ports and settings before you start them. Nothing in the folders is changed.",
            "Find servers in folders", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (confirm != System.Windows.MessageBoxResult.Yes) return;

        ServerViewModel? last = null;
        foreach (var (dir, plugin) in found)
        {
            var srv = earlier.FirstOrDefault(e => ConfigService.SamePath(e.InstallPath, dir));
            if (srv == null)
            {
                var name = System.IO.Path.GetFileName(dir.TrimEnd('\\', '/'));
                var (gp, qp, sp) = AllocatePorts(plugin.DefaultPort, plugin.DefaultQueryPort, plugin.DefaultSteamPort);
                srv = new GameServer
                {
                    GameId = plugin.GameId, DisplayName = name, ServerName = name, InstallPath = dir,
                    ServerPort = gp, QueryPort = qp, SteamPort = sp, MaxPlayers = plugin.DefaultMaxPlayers,
                    GameSpecificSettings = plugin.GetDefaultSettings(),
                };
            }
            else if (Servers.Any(v => v.Server.Id == srv.Id)) srv.Id = Guid.NewGuid().ToString();
            srv.Status = ServerStatus.Stopped;
            srv.AutoStart = false;   // nothing starts by itself right after a restore
            var vm = MakeVm(srv);
            vm.ServerNumber = Servers.Count + 1;
            Servers.Add(vm);
            last = vm;
        }
        if (last != null) SelectedServer = last;
        Save();
        RefreshCounts();
    }

    [RelayCommand]
    private void ConfirmAddServer()
    {
        if (NewServerGame == null || string.IsNullOrWhiteSpace(NewServerName)) return;

        var srv = new GameServer
        {
            GameId        = NewServerGame.GameId,
            DisplayName   = NewServerName,
            ServerName    = NewServerName,
            InstallPath   = NewServerInstall,
            ServerPort    = NewServerPort,
            QueryPort     = NewServerQueryPort,
            SteamPort     = NewServerSteamPort,
            MaxPlayers    = NewServerGame.DefaultMaxPlayers,
            Status        = ServerStatus.NotInstalled,
            GameSpecificSettings = NewServerGame.GetDefaultSettings(),
        };

        var vm = MakeVm(srv);
        vm.ServerNumber = Servers.Count + 1;
        Servers.Add(vm);
        SelectedServer = vm;
        ShowAddDialog  = false;
        Save();
        RefreshCounts();
    }

    [RelayCommand]
    private void CloneServer(ServerViewModel? source)
    {
        if (source == null) return;
        var clone = BuildCopyOf(source.Server, $"{source.Server.DisplayName} (Copy)");
        if (clone == null) return;

        var vm = MakeVm(clone);
        vm.ServerNumber = Servers.Count + 1;
        Servers.Add(vm);
        SelectedServer = vm;
        Save();
        RefreshCounts();
        source.CopyCustomImageTo(clone.Id);
    }

    /// <summary>
    /// "Restore as new server" on a backup of the selected server: a copy of that server (same settings, new
    /// ports and folder) is made and filled from the backup — the game is downloaded first when the backup holds
    /// only the saves. The original server and its files are not touched.
    /// </summary>
    [RelayCommand]
    private async Task RestoreBackupAsNewServer(Services.BackupEntry? entry)
    {
        var source = SelectedServer;
        if (entry == null || source == null) return;
        try
        {
            if (_backup.SharedLocationEntries(source.Server, entry.FilePath).Count > 0)
            {
                System.Windows.MessageBox.Show(Services.BackupService.SharedLocationMessage, "Restore as new server",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("The backup could not be read: " + ex.Message, "Restore as new server",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        var name  = $"{source.Server.DisplayName} (restored {entry.CreatedAt:dd.MM HH.mm})";
        var copy  = BuildCopyOf(source.Server, name);
        if (copy == null) return;
        var answer = System.Windows.MessageBox.Show(
            $"Make a new server \"{name}\" from the backup taken {entry.CreatedAt:dd.MM.yyyy HH:mm}?\n\n"
            + $"Folder: {copy.InstallPath}\nPorts: {copy.ServerPort} (query {copy.QueryPort})\n\n"
            + "It gets the same settings as the original and its own ports and folder. If the backup holds only the saves, "
            + "the game is downloaded first. The original server is not changed.",
            "Restore as new server", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer != System.Windows.MessageBoxResult.Yes) return;

        var vm = MakeVm(copy);
        vm.ServerNumber = Servers.Count + 1;
        Servers.Add(vm);
        SelectedServer = vm;
        Save();
        RefreshCounts();
        source.CopyCustomImageTo(copy.Id);
        await vm.RunRestoreFromBackupAsync(source.Server, entry);
        Save();
    }

    // Same settings as src, fresh ports, its own folder next to src's (a unique one when the name is taken).
    private GameServer? BuildCopyOf(GameServer src, string cloneName)
    {
        var plugin = GameRegistry.Get(src.GameId);
        if (plugin == null) return null;

        // Allocate fresh ports so clone doesn't conflict
        var (gp, qp, sp) = AllocatePorts(src.ServerPort, src.QueryPort, src.SteamPort);

        // Build a unique name and install path
        var safeName  = string.Join("_", cloneName.Split(System.IO.Path.GetInvalidFileNameChars()));
        var parent    = System.IO.Path.GetDirectoryName(src.InstallPath) ?? _config.DefaultInstallRoot;
        var clonePath = System.IO.Path.Combine(parent, safeName);
        for (int n = 2; System.IO.Directory.Exists(clonePath) || Servers.Any(s => string.Equals(s.Server.InstallPath, clonePath, StringComparison.OrdinalIgnoreCase)); n++)
            clonePath = System.IO.Path.Combine(parent, $"{safeName} {n}");

        var clone = new GameServer
        {
            GameId               = src.GameId,
            DisplayName          = cloneName,
            ServerName           = cloneName,
            InstallPath          = clonePath,
            ServerPort           = gp,
            QueryPort            = qp,
            SteamPort            = sp,
            RconPort             = src.RconPort > 0 ? gp + 10 : 0,
            MaxPlayers           = src.MaxPlayers,
            AutoRestart          = src.AutoRestart,
            AutoUpdate           = src.AutoUpdate,
            UpdateOnlyWhenEmpty  = src.UpdateOnlyWhenEmpty,
            AnnouncePendingUpdate = src.AnnouncePendingUpdate,
            AutoUpdateMods       = src.AutoUpdateMods,
            DailyRestartEnabled  = src.DailyRestartEnabled,
            DailyRestartTime     = src.DailyRestartTime,
            DiscordAlertsEnabled = src.DiscordAlertsEnabled,
            BackupEnabled        = src.BackupEnabled,
            BackupRetention      = src.BackupRetention,
            Gslt                 = src.Gslt,
            CpuAffinityMask      = src.CpuAffinityMask,
            ProcessPriority      = src.ProcessPriority,
            Status               = ServerStatus.NotInstalled,
            GameSpecificSettings = new Dictionary<string, string>(src.GameSpecificSettings),
        };
        return clone;
    }

    [RelayCommand]
    private async Task RemoveServerAsync(ServerViewModel? vm)
    {
        if (vm == null) return;

        var dlg = new WGS.Views.RemoveServerDialog(vm.Server.DisplayName)
        {
            Owner = WpfApplication.Current.MainWindow,
        };
        dlg.ShowDialog();

        if (dlg.Result == WGS.Views.RemoveServerResult.Cancel) return;

        if (vm.IsRunning)
        {
            await vm.StopCommand.ExecuteAsync(null);
            // Wait for the process to fully release file handles before deleting
            var inst = _manager.GetInstance(vm.Server.Id);
            if (inst?.Process != null)
            {
                try { await inst.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch { /* timeout or already exited */ }
            }
            await Task.Delay(500); // extra buffer for OS handle release
        }

        // A server can be deleted while stopped-and-armed (Wake on Demand actively listening on
        // its port) — nothing else ever calls Disarm for that case (its only other call site is
        // the Running-transition handler above), so the listener task and the firewall rule
        // WakeOnDemandService.Arm just added for it would otherwise keep running/open forever,
        // outliving the deleted server entry entirely. Harmless no-op if it was never armed.
        _wakeOnDemand.Disarm(vm.Server.Id);
        if (vm.Server.FirewallAutoManage) FirewallService.RemoveRules(vm.Server);

        if (dlg.Result == WGS.Views.RemoveServerResult.RemoveWithFiles
            && System.IO.Directory.Exists(vm.Server.InstallPath))
        {
            try { System.IO.Directory.Delete(vm.Server.InstallPath, recursive: true); }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    $"File deletion failed:\n{ex.Message}",
                    "Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
        }

        vm.Dispose();
        Servers.Remove(vm);
        if (SelectedServer == vm) SelectedServer = Servers.FirstOrDefault();
        SaveServerList(allowEmpty: Servers.Count == 0);   // removing the last server is the one case where an empty list is meant
        RefreshCounts();
    }

    [RelayCommand]
    private async Task BackupAllAsync()
    {
        foreach (var vm in Servers)
            await vm.CreateBackupCommand.ExecuteAsync(null);
        // The per-server backups hold game data only: also keep WGS's own server list, settings and dashboard users.
        await Task.Run(() => _config.BackupWgsConfig());
    }

    [RelayCommand]
    private void OpenDashboard()
    {
        SelectedServer   = null;
        ShowDashboard    = true;
        ShowSettingsPage = false;
        ShowSupport      = false;
        ShowMachines     = false;
        DebugLog("OpenDashboard");
    }

    [RelayCommand]
    private void OpenSupport()
    {
        SelectedServer   = null;
        ShowSupport      = true;
        ShowDashboard    = false;
        ShowSettingsPage = false;
        ShowMachines     = false;
        DebugLog("OpenSupport");
    }

    [RelayCommand]
    private void OpenMachines()
    {
        SelectedServer   = null;
        ShowMachines     = true;
        ShowDashboard    = false;
        ShowSettingsPage = false;
        ShowSupport      = false;
        DebugLog("OpenMachines");
    }

    // ── User Management ───────────────────────────────────────────────────────

    public List<Services.AuditEntry> AuditLog => _users.GetAuditLog(50);

    [RelayCommand]
    private void SetUserAllowedServers(Services.WgsUser? user)
    {
        if (user == null) return;
        var tokens = user.AllowedServersInput.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Accept server DISPLAY NAMES (what the user actually knows), matched case-insensitively —
        // falls back to the raw token as-is if nothing matches, so a pasted ID still works too.
        var newIds = tokens.Select(t =>
            Servers.FirstOrDefault(s => string.Equals(s.Server.DisplayName, t, StringComparison.OrdinalIgnoreCase))?.Server.Id
            ?? t);
        // Adds to the existing set rather than replacing it — typing one more server and clicking
        // Add must not silently drop the ones already granted.
        var merged = user.AllowedServerIds.Union(newIds, StringComparer.OrdinalIgnoreCase);
        _users.SetAllowedServers(user.Id, merged, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void RemoveUserAllowedServer(Services.WgsUser? user)
    {
        if (user == null) return;
        var tokens = user.AllowedServersInput.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var idsToRemove = tokens.Select(t =>
            Servers.FirstOrDefault(s => string.Equals(s.Server.DisplayName, t, StringComparison.OrdinalIgnoreCase))?.Server.Id
            ?? t);
        var remaining = user.AllowedServerIds.Except(idsToRemove, StringComparer.OrdinalIgnoreCase);
        _users.SetAllowedServers(user.Id, remaining, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void ClearUserAllowedServers(Services.WgsUser? user)
    {
        if (user == null) return;
        _users.SetAllowedServers(user.Id, [], "admin");
        RefreshUsers();
    }

    /// <summary>Resolves a user's AllowedServerIds back to their display names for the Settings
    /// UI — raw IDs aren't something the user should ever have to read or type.</summary>
    public string ResolveAllowedServersLabel(Services.WgsUser user)
    {
        if (user.AllowedServerIds.Count == 0) return "All servers";
        var names = user.AllowedServerIds.Select(id =>
            Servers.FirstOrDefault(s => s.Server.Id == id)?.Server.DisplayName ?? id);
        return string.Join(", ", names);
    }

    [RelayCommand]
    private void AddUser(System.Windows.Controls.PasswordBox? pwBox)
    {
        if (string.IsNullOrWhiteSpace(NewUserName) || pwBox == null) return;
        var role = Enum.TryParse<Services.UserRole>(NewUserRole, out var r) ? r : Services.UserRole.Viewer;
        _users.CreateUser(NewUserName, pwBox.Password, role);
        _users.WriteAudit("admin", "create_user", $"user={NewUserName} role={role}");
        NewUserName = string.Empty;
        pwBox.Clear();
        RefreshUsers();
    }

    [RelayCommand]
    private void CopyUserToken(Services.WgsUser? user)
    {
        if (user == null) return;
        try { System.Windows.Clipboard.SetText(user.Token); } catch { }
    }

    [RelayCommand]
    private void RegenerateToken(Services.WgsUser? user)
    {
        if (user == null) return;
        _users.RegenerateToken(user.Id, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void DisableUserTwoFactor(Services.WgsUser? user)
    {
        if (user == null || !user.TwoFactorEnabled) return;
        var result = System.Windows.MessageBox.Show(
            $"Turn off two-factor sign-in for \"{user.Username}\"?\n\nDashboard sign-in goes back to username and password only. "
            + "The user can turn it on again in the web dashboard (Account).",
            "Confirm", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (result != System.Windows.MessageBoxResult.Yes) return;
        _users.DisableTwoFactor(user.Id, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void ToggleEnabled(Services.WgsUser? user)
    {
        if (user == null) return;
        _users.SetEnabled(user.Id, !user.IsEnabled, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void ChangeUserRole(Services.WgsUser? user)
    {
        if (user == null) return;
        var newRole = user.Role == Services.UserRole.Admin
            ? Services.UserRole.Viewer
            : Services.UserRole.Admin;
        _users.ChangeRole(user.Id, newRole, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void ChangeUserPassword(Services.WgsUser? user)
    {
        if (user == null || string.IsNullOrWhiteSpace(user.PasswordInput)) return;
        _users.ChangePassword(user.Id, user.PasswordInput, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void DeleteUser(Services.WgsUser? user)
    {
        if (user == null) return;
        var result = System.Windows.MessageBox.Show(
            $"Delete user \"{user.Username}\"?", "Confirm",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        if (result != System.Windows.MessageBoxResult.Yes) return;
        _users.DeleteUser(user.Id, "admin");
        RefreshUsers();
    }

    [RelayCommand]
    private void RefreshAuditLog() => OnPropertyChanged(nameof(AuditLog));

    [RelayCommand]
    private void ClearAuditLog()
    {
        var result = System.Windows.MessageBox.Show(
            "Permanently delete all audit log entries? This cannot be undone.", "Confirm",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        if (result != System.Windows.MessageBoxResult.Yes) return;
        _users.ClearAuditLog("admin");
        OnPropertyChanged(nameof(AuditLog));
    }

    private void RefreshUsers()
    {
        OnPropertyChanged(nameof(Users));
        OnPropertyChanged(nameof(AuditLog));
    }

    // ── Remote Machines (Master side) ────────────────────────────────────────

    [RelayCommand]
    private void AddMachine()
    {
        if (string.IsNullOrWhiteSpace(NewMachineUrl)) return;
        var def = new Models.MachineDefinition
        {
            Name    = string.IsNullOrWhiteSpace(NewMachineName) ? NewMachineUrl : NewMachineName,
            Url     = NewMachineUrl.TrimEnd('/'),
            Token   = NewMachineToken,
            Enabled = true,
        };
        _remoteMachines.AddMachine(def);
        NewMachineName  = string.Empty;
        NewMachineUrl   = string.Empty;
        NewMachineToken = string.Empty;
    }

    [RelayCommand]
    private void RemoveMachine(MachineViewModel? vm)
    {
        if (vm == null) return;
        _remoteMachines.RemoveMachine(vm.Definition.Id);
    }

    [RelayCommand]
    private void OpenPluginCreator()
    {
        var vm  = new PluginCreatorViewModel();
        var win = new PluginCreatorView(vm);
        win.Owner = WpfApplication.Current.MainWindow;
        bool created = false;
        vm.PluginCreated += () => created = true;
        win.ShowDialog();
        if (vm.BrowseCommunity) { OpenCommunityPlugins(); return; }
        if (created)
        {
            OnPropertyChanged(nameof(AvailableGames));
            System.Windows.MessageBox.Show(
                $"✅ Game module '{vm.GameName}' created! You can now add a server using it.",
                "Module created",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
    }

    private void OpenCommunityPlugins()
    {
        var service = new WGS.Services.CommunityPluginService(WGS.Services.CommunityPluginService.FolderFor(_config.AppDataPath));
        var vm = new CommunityPluginsViewModel(service)
        {
            ServersUsingGame = gameId => Servers.Count(s => s.Server.GameId == gameId),
        };
        vm.GamesChanged += () => OnPropertyChanged(nameof(AvailableGames));
        var win = new WGS.Views.CommunityPluginsWindow(vm) { Owner = WpfApplication.Current.MainWindow };
        win.ShowDialog();
    }

    [RelayCommand]
    private void ImportCsPlugin()
    {
        using var dlg = new System.Windows.Forms.OpenFileDialog
        {
            Title  = "Import plugin (.cs)",
            Filter = "C# source files (*.cs)|*.cs",
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        string source;
        try { source = System.IO.File.ReadAllText(dlg.FileName); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Cannot read file: {ex.Message}", "Import failed",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }
        if (WGS.Services.WindowsGsmPluginConverter.LooksLikeWindowsGsm(source))
        {
            ImportWindowsGsmPlugin(source);
            return;
        }

        var (plugin, error) = WGS.Services.PluginCompilerService.CompileAndLoad(dlg.FileName);
        if (plugin == null)
        {
            System.Windows.MessageBox.Show(error, "Import failed",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }

        var previous = GameRegistry.Get(plugin.GameId);
        // A plugin imported (or installed) earlier is compiled into an assembly of its own: a newer version replaces it.
        if (previous != null && previous is not CustomGamePlugin && previous.GetType().Assembly != typeof(GameRegistry).Assembly)
        {
            if (System.Windows.MessageBox.Show(
                    $"'{previous.GameName}' was imported earlier. Replace it with this file?",
                    "Import", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question)
                != System.Windows.MessageBoxResult.Yes) return;
        }
        else if (previous != null)
        {
            System.Windows.MessageBox.Show(
                $"Plugin '{plugin.GameId}' is already registered.",
                "Import", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        GameRegistry.Register(plugin);
        OnPropertyChanged(nameof(AvailableGames));
        // Kept in WGS_Data\plugins so it is loaded again when WGS starts (before, an imported plugin was gone after a restart).
        var kept = true;
        try { WGS.Services.CommunityPluginService.KeepImported(_config.AppDataPath, dlg.FileName, plugin); }
        catch { kept = false; }
        System.Windows.MessageBox.Show(
            $"✅ Plugin '{plugin.GameName}' imported successfully!" +
            (kept ? "" : "\n\nIt could not be saved in WGS_Data\\plugins, so import it again after restarting WGS."),
            "Import", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
    }

    /// <summary>A WindowsGSM plugin can't run in WGS: say so, point to the built-in game when WGS has one, and
    /// otherwise offer to turn a plain SteamCMD plugin into a custom game.</summary>
    private void ImportWindowsGsmPlugin(string source)
    {
        const string title = "WindowsGSM plugin";
        WGS.Services.WindowsGsmPluginConverter.Result r;
        try { r = WGS.Services.WindowsGsmPluginConverter.Analyze(source); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"This is a WindowsGSM plugin, and it could not be read: {ex.Message}", title,
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }
        var who = r.PluginName + (r.Author.Length > 0 ? $" by {r.Author}" : "");

        if (r.BuiltIn != null)
        {
            System.Windows.MessageBox.Show(
                $"This is a WindowsGSM plugin ({who}).\n\nWGS supports {r.BuiltIn.GameName} already, built in — no plugin is needed. " +
                "Click Add Server and pick it from the list.",
                title, System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }
        if (r.Definition == null)
        {
            System.Windows.MessageBox.Show(
                $"This is a WindowsGSM plugin ({who}). WindowsGSM plugins are written for WindowsGSM's own program code, so WGS can't load them.\n\n" +
                $"It can't be converted automatically either: {r.Reason}\n\n" +
                "For this game a plugin written for WGS is needed (Import plugin takes WGS plugins).",
                title, System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        var d = r.Definition;
        var existing = GameRegistry.Get(d.GameId);
        if (existing != null && existing is not CustomGamePlugin)
        {
            System.Windows.MessageBox.Show($"A built-in game already uses the id \"{d.GameId}\" — nothing was changed.", title,
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }
        var stop = d.UseCtrlCStop ? "Ctrl+C (the server saves and exits)"
                 : d.StopCommand.Length > 0 ? $"console command \"{d.StopCommand}\"" : "the server process is ended";
        var summary =
            $"This is a WindowsGSM plugin ({who}). WGS can't run it, but it can make a custom game from it:\n\n" +
            $"Game: {d.GameName}\nSteam app: {d.SteamAppId}\nProgram: {d.Executable}\n" +
            $"Port {d.DefaultPort}, query port {d.DefaultQueryPort}, max players {d.DefaultMaxPlayers}\n" +
            $"Start arguments: {(d.StartArguments.Length > 0 ? d.StartArguments : "(none)")}\nStop: {stop}\n" +
            (r.Notes.Count > 0 ? "\nCheck:\n• " + string.Join("\n• ", r.Notes.Distinct()) + "\n" : "") +
            (existing != null ? $"\nThe custom game \"{existing.GameName}\" made from it earlier is replaced.\n" : "") +
            (_config.ServiceModeEnabled ? "\nNote: custom games are used by the WGS window; the background service doesn't load them yet.\n" : "") +
            "\nCreate the custom game?";
        if (System.Windows.MessageBox.Show(summary, title, System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes) return;

        try
        {
            GameRegistry.SaveCustomPlugin(d, PluginCreatorViewModel.PluginsPath);
            GameRegistry.LoadCustomPlugins(PluginCreatorViewModel.PluginsPath);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Saving the custom game failed: {ex.Message}", title,
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }
        OnPropertyChanged(nameof(AvailableGames));
        System.Windows.MessageBox.Show($"✅ Custom game '{d.GameName}' created. Click Add Server to make a server with it; " +
            "its start arguments can be adjusted per server with Custom arguments.",
            title, System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
    }

    [RelayCommand]
    private void ExportCsPlugin()
    {
        // Pick which plugin to export
        var all = AvailableGames.ToList();
        if (all.Count == 0) return;

        var win = new WGS.Views.ExportPluginDialog(all);
        win.Owner = WpfApplication.Current.MainWindow;
        if (win.ShowDialog() != true || win.SelectedPlugin == null) return;

        var plugin = win.SelectedPlugin;
        using var save = new System.Windows.Forms.SaveFileDialog
        {
            Title            = "Export plugin as .cs",
            Filter           = "C# source files (*.cs)|*.cs",
            FileName         = $"{plugin.GameId}_plugin.cs",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (save.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        try
        {
            WGS.Services.PluginExporterService.ExportToFile(plugin, save.FileName);
            System.Windows.MessageBox.Show(
                $"✅ Plugin '{plugin.GameName}' exported to:\n{save.FileName}",
                "Export", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Export failed: {ex.Message}", "Export",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var win = new WGS.Views.SettingsWindow(Settings, this);
        win.Owner = WpfApplication.Current.MainWindow;
        win.ShowDialog();
    }

    /// <summary>Service mode: the last RCON password this window had for each server.</summary>
    private readonly Dictionary<string, string> _rconPasswords = [];

    [RelayCommand]
    public void Save() => SaveServerList(allowEmpty: false);

    private void SaveServerList(bool allowEmpty)
    {
        // In service mode the service records each running server's PID in servers.json (so a restarted service can
        // reattach) and any RCON password it created at start. This window's copies are older: writing them back as
        // they are would reset the PIDs to 0 and erase the password.
        if (_config.UsesServiceBackend)
        {
            try
            {
                var saved = _config.LoadServers().ToDictionary(s => s.Id);
                foreach (var v in Servers)
                {
                    saved.TryGetValue(v.Server.Id, out var disk);
                    v.Server.RunningPid = disk?.RunningPid ?? 0;

                    // Take over a password that is new on disk; one the user cleared here stays cleared.
                    if (!string.IsNullOrEmpty(v.Server.RconPassword))
                        _rconPasswords[v.Server.Id] = v.Server.RconPassword;
                    else if (!string.IsNullOrEmpty(disk?.RconPassword)
                             && disk.RconPassword != _rconPasswords.GetValueOrDefault(v.Server.Id))
                        v.Server.RconPassword = _rconPasswords[v.Server.Id] = disk.RconPassword;
                }
            }
            catch { }
        }
        _config.SaveServers(Servers.Select(v => v.Server), allowEmpty);
    }

    private System.Timers.Timer? _serviceStateTimer;
    private bool _serviceStatePollBusy;

    /// <summary>Service mode: mirrors the service's server states and console output into this window.</summary>
    private async Task PollServiceStatesAsync()
    {
        if (_serviceStatePollBusy) return;
        _serviceStatePollBusy = true;
        try
        {
            var states = await _backend.GetServerStatesAsync();
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
            {
                foreach (var (id, status, uptime) in states)
                {
                    var vm = FindServer(id);
                    if (vm == null) continue;
                    vm.ApplyServiceState(status, uptime);
                    vm.EnsureServicePerfMonitoring();
                }
                RefreshCounts();
                OnPropertyChanged(nameof(HasRunningServers));
                OnPropertyChanged(nameof(CanInstallUpdate));
                _tray.SetStatus(RunningCount, TotalServers);
            });

            var vms = WpfApplication.Current?.Dispatcher?.Invoke(() => Servers.ToList()) ?? [];
            foreach (var vm in vms)
                if (vm.NeedsServiceLogPoll) await vm.PollServiceLogAsync();
        }
        catch { /* service not reachable right now — keep the last known states */ }
        finally { _serviceStatePollBusy = false; }
    }

    private void RefreshCounts()
    {
        OnPropertyChanged(nameof(TotalServers));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(StoppedCount));
    }

    private static void DebugLog(string msg)
    {
        try
        {
            var path = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WGS", "crash.log");
            System.IO.File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] NAV: {msg}\n");
        }
        catch { }
    }

    /// <summary>
    /// Returns all port numbers already assigned to any existing WGS server.
    /// </summary>
    private HashSet<int> UsedPorts()
    {
        var used = new HashSet<int>();
        foreach (var vm in Servers)
        {
            used.Add(vm.Server.ServerPort);
            if (vm.Server.QueryPort  > 0) used.Add(vm.Server.QueryPort);
            if (vm.Server.SteamPort  > 0) used.Add(vm.Server.SteamPort);
        }
        return used;
    }

    /// <summary>
    /// Given default ports from a plugin, increments each until it finds
    /// a combination where no port overlaps with existing servers.
    /// Keeps the relative offsets between game/query/steam intact.
    /// </summary>
    private (int game, int query, int steam) AllocatePorts(int defGame, int defQuery, int defSteam)
    {
        var used  = UsedPorts();
        int offset = 0;
        while (offset < 1000)
        {
            int gp = defGame  + offset;
            int qp = defQuery > 0 ? defQuery + offset : 0;
            int sp = defSteam > 0 ? defSteam + offset : 0;

            bool clash = used.Contains(gp)
                      || (qp > 0 && used.Contains(qp))
                      || (sp > 0 && used.Contains(sp));
            if (!clash)
                return (gp, qp > 0 ? qp : defQuery, sp);

            offset++;
        }
        // Fallback: return defaults unchanged
        return (defGame, defQuery, defSteam);
    }
}
