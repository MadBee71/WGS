using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WGS.Games;
using WGS.Models;
using WGS.Services;

namespace WGS.ViewModels;

public partial class ServerViewModel : BaseViewModel, IDisposable
{
    // Lifecycle/console/backups route through this — LocalServerBackend (in-process, today's
    // behavior) or, in service mode, RemoteServerBackend (HTTP to the background service). See
    // Services/IServerBackend.cs. Everything not yet covered by that interface (mods, workshop,
    // templates, config editor, scheduled tasks, sourcemod) still calls its service directly
    // below, unaffected in all-in-one mode but not yet available when running in service mode.
    private readonly IServerBackend _backend;
    private readonly ServerManagerService  _manager;
    private readonly SteamCmdService       _steamCmd;
    private readonly BackupService         _backup;
    private readonly NotificationService   _notifications;
    private readonly PerformanceMonitorService _perfMonitor;
    private readonly ConfigService         _config;
    private readonly ModManagerService     _mods;
    private readonly SourceModService      _sourceMod;
    private readonly ConfigEditorService   _configEditor;
    private readonly PlayerStatsService    _playerStats;
    private readonly PerfHistoryService    _perfHistory;
    private readonly SteamWorkshopService  _workshop;
    private readonly WorkshopDbService     _workshopDb;
    private readonly TemplateService        _templates;
    private readonly ScheduledTaskService   _scheduler;
    private readonly NetworkMonitorService  _network;
    private readonly GroupBanListService    _groupBans;
    private readonly ServerHygieneService   _hygiene;
    private readonly ConfigPresetService    _presets;
    private readonly WakeOnDemandService    _wakeService;
    private RconService? _rcon;
    private readonly SemaphoreSlim _rconLock  = new(1, 1);
    private readonly object        _perfLock  = new();
    private System.Timers.Timer?   _updateTimer;

    public GameServer Server { get; }
    public IGamePlugin? Plugin { get; }

    /// <summary>False for games WGS has no way to send in-game messages to (e.g. Satisfactory).</summary>
    public bool CanMessagePlayers => Plugin?.GetBroadcastCommand("test") != null;
    public string AnnouncePendingUpdateLabel => CanMessagePlayers
        ? "Tell players an update is waiting"
        : "Tell players an update is waiting (this game cannot receive messages from WGS)";
    /// <summary>True for games whose mods WGS can keep up to date.</summary>
    public bool SupportsModAutoUpdate => ModAutoUpdate.IsSupported(Plugin);
    public string ModAutoUpdateToolTip =>
        "Used with 'Auto-update periodically': when a mod has a newer version, the server is restarted to update it. "
        + (Plugin is IThunderstorePlugin
            ? "Mods are also updated when the server is started from WGS. Players need the same mod versions as the server, so leave this off if you pin versions with a profile code or a modpack."
            : "The server downloads the new version itself while it starts.");
    private const int MaxConsoleLines = 2000;
    public ObservableCollection<ConsoleMessage> Log { get; } = [];
    public ObservableCollection<BackupEntry> Backups { get; } = [];
    /// <summary>The server's history (Action Log tab), newest first — loaded when the tab is opened.</summary>
    public ObservableCollection<ServerEvent> History { get; } = [];
    [ObservableProperty] private string _historyStatus = string.Empty;
    private bool _historyWanted;
    private int _historyLoading;

    [ObservableProperty] private int _serverNumber;

    [ObservableProperty] private string _consoleInput = string.Empty;
    [ObservableProperty] private int _installProgress;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private double _cpuPercent;
    [ObservableProperty] private long _memoryMb;
    [ObservableProperty] private long _ramBarMax = 4096;

    partial void OnMemoryMbChanged(long value)
    {
        if (value > RamBarMax) RamBarMax = Math.Max(value + value / 4, 4096);
    }
    [ObservableProperty] private bool _rconConnected;
    [ObservableProperty] private string _consoleFilter   = string.Empty;
    [ObservableProperty] private string _modStatusText   = string.Empty;
    [ObservableProperty] private bool   _modBusy;

    // Config editor
    [ObservableProperty] private List<Services.ConfigFileEntry> _configFiles = [];
    [ObservableProperty] private Services.ConfigFileEntry? _selectedConfigFile;
    [ObservableProperty] private string _configContent = string.Empty;

    // Config Presets
    [ObservableProperty] private List<Services.ConfigPreset> _availablePresets = [];
    [ObservableProperty] private Services.ConfigPreset? _selectedPreset;

    // Players — reaaliaikainen lista
    [ObservableProperty] private List<Models.OnlinePlayer>    _onlinePlayers  = [];
    [ObservableProperty] private List<Services.PlayerSession> _playerHistory  = [];
    [ObservableProperty] private List<Services.PlayerStats>   _playerStatsList = [];
    [ObservableProperty] private List<Services.PlayerStats>   _mostActivePlayers = [];
    [ObservableProperty] private List<HourBar> _hourlyActivity = [];

    public class HourBar
    {
        public int Hour    { get; set; }
        public int Count   { get; set; }
        public double HeightFraction { get; set; } // 0..1, relative to the busiest hour
        public string Label => $"{Hour:D2}";
    }

    private void RefreshActivityStats()
    {
        MostActivePlayers = _playerStats.GetMostActivePlayers(Server.Id, 30, 10);
        var hourly = _playerStats.GetHourlyActivity(Server.Id);
        var max = Math.Max(1, hourly.Max());
        HourlyActivity = Enumerable.Range(0, 24)
            .Select(h => new HourBar { Hour = h, Count = hourly[h], HeightFraction = hourly[h] / (double)max })
            .ToList();
    }
    [ObservableProperty] private string _kickReason  = string.Empty;
    [ObservableProperty] private string _banReason   = string.Empty;

    private System.Timers.Timer? _playerRefreshTimer;

    // Performance history
    [ObservableProperty] private OxyPlot.PlotModel _perfPlot = CreateEmptyPlot();
    private OxyPlot.PlotModel?          _perfModel;
    private OxyPlot.Series.LineSeries?  _cpuSeries;
    private OxyPlot.Series.LineSeries?  _memSeries;
    [ObservableProperty] private int _perfRangeMinutes = 15;
    partial void OnPerfRangeMinutesChanged(int _) => UpdatePerfChart();
    public IReadOnlyList<int> PerfRangeOptions { get; } = [5, 15, 30, 60];

    // Workshop
    [ObservableProperty] private List<Services.WorkshopMod>    _workshopDbMods = [];
    [ObservableProperty] private List<Services.WorkshopItem>   _workshopSearchResults = [];
    [ObservableProperty] private List<Services.WorkshopMod>    _outdatedMods = [];
    [ObservableProperty] private string _workshopItemId      = string.Empty;
    [ObservableProperty] private string _workshopSearchQuery = string.Empty;
    [ObservableProperty] private bool   _workshopBusy;
    [ObservableProperty] private string _workshopItemIdPreview = string.Empty;
    private System.Timers.Timer? _workshopIdLookupTimer;
    private ulong _workshopIdLookupPending; // written before timer Start, read inside handler

    partial void OnWorkshopItemIdChanged(string value)
    {
        _workshopIdLookupTimer?.Stop();
        WorkshopItemIdPreview = string.Empty;
        if (!ulong.TryParse(value, out var id) || id == 0) return;

        _workshopIdLookupPending = id;

        if (_workshopIdLookupTimer == null)
        {
            _workshopIdLookupTimer = new System.Timers.Timer(500) { AutoReset = false };
            // Handler registered once — reads _workshopIdLookupPending set before each Start()
            _workshopIdLookupTimer.Elapsed += (_, _) => _ = LookupWorkshopItemNameAsync(_workshopIdLookupPending);
        }
        else
        {
            _workshopIdLookupTimer.Interval = 500;
        }
        _workshopIdLookupTimer.Start();
    }

    private async Task LookupWorkshopItemNameAsync(ulong id)
    {
        var title = await Services.SteamWorkshopService.TryGetItemTitleAsync(id);
        if (ulong.TryParse(WorkshopItemId, out var current) && current != id) return; // stale lookup, ID changed since
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
            WorkshopItemIdPreview = title ?? "(not found)");
    }

    // Scheduled tasks
    [ObservableProperty] private List<Services.ScheduledTask> _scheduledTasks = [];

    // Resource limits
    [ObservableProperty] private long _maxRamMb;
    partial void OnMaxRamMbChanged(long value) => Server.MaxRamMb = value;

    // Wake on Demand / Shut down when empty — wrapped (rather than bound straight to the Server
    // model, like most other settings) because toggling either one needs to take effect live via
    // WakeOnDemandService, not just on the next natural start/stop transition. Previously these
    // bound directly to Server.WakeOnDemand etc., so flipping the checkbox while already stopped
    // (or already running, for Shut down when empty) silently did nothing until the server was
    // next started and stopped again.
    [ObservableProperty] private bool _wakeOnDemand;
    partial void OnWakeOnDemandChanged(bool value)
    {
        Server.WakeOnDemand = value;
        ApplyWakeOnDemandState();
    }

    [ObservableProperty] private bool _wakeOnDemandPortTrigger;
    partial void OnWakeOnDemandPortTriggerChanged(bool value)
    {
        Server.WakeOnDemandPortTrigger = value;
        ApplyWakeOnDemandState();
    }

    private void ApplyWakeOnDemandState()
    {
        // Arming binds a UDP/TCP socket to the server's port — only safe while nothing else
        // (i.e. the game process itself) already owns that port.
        if (ServiceMode) return; // the service owns the wake sockets
        if (Server.Status is not (ServerStatus.Stopped or ServerStatus.Error)) return;
        if (Server.WakeOnDemand && Server.WakeOnDemandPortTrigger) _wakeService.Arm(Server);
        else _wakeService.Disarm(Server.Id);
    }

    [ObservableProperty] private bool _shutDownWhenEmpty;
    partial void OnShutDownWhenEmptyChanged(bool value)
    {
        Server.ShutDownWhenEmpty = value;
        if (ServiceMode || !IsRunning) return; // the service runs idle-shutdown; idle-shutdown only matters while running; takes effect on next start otherwise
        if (value) _wakeService.ArmIdleShutdown(Server);
        else _wakeService.DisarmIdleShutdown(Server.Id);
    }

    // Backup retention
    [ObservableProperty] private int _backupRetention;
    partial void OnBackupRetentionChanged(int value) => Server.BackupRetention = value;
    [ObservableProperty] private int _backupMaxAgeDays;
    partial void OnBackupMaxAgeDaysChanged(int value) => Server.BackupMaxAgeDays = value;
    [ObservableProperty] private bool _useIncrementalBackups;
    partial void OnUseIncrementalBackupsChanged(bool value) => Server.UseIncrementalBackups = value;
    [ObservableProperty] private int _fullBackupEveryN;
    partial void OnFullBackupEveryNChanged(int value) => Server.FullBackupEveryN = value;

    public bool HasWorkshop => _workshop.SupportsWorkshop(Plugin);
    public bool HasPlayerCommands => Plugin?.GetPlayersCommand() != null
                                  || Plugin?.GetKickCommand("") != null;

    public FileBrowserViewModel FileBrowser { get; } = new();
    public List<Models.ServerTemplate> GameTemplates => FilteredTemplates;

    // ── Template filter ───────────────────────────────────────────────────────
    [ObservableProperty] private string _templateFilterCategory = string.Empty;
    [ObservableProperty] private string _templateFilterTag      = string.Empty;

    partial void OnTemplateFilterCategoryChanged(string _) => OnPropertyChanged(nameof(FilteredTemplates));
    partial void OnTemplateFilterTagChanged(string _)      => OnPropertyChanged(nameof(FilteredTemplates));

    public List<Models.ServerTemplate> FilteredTemplates
    {
        get
        {
            var all = _templates.ForGame(Server.GameId);
            if (!string.IsNullOrWhiteSpace(TemplateFilterCategory))
                all = all.Where(t => t.Category.Equals(TemplateFilterCategory,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            if (!string.IsNullOrWhiteSpace(TemplateFilterTag))
                all = all.Where(t => t.Tags.Contains(TemplateFilterTag,
                    StringComparer.OrdinalIgnoreCase)).ToList();
            return all.ToList();
        }
    }

    public List<string> AvailableCategories =>
        _templates.ForGame(Server.GameId)
                  .Select(t => t.Category)
                  .Where(c => !string.IsNullOrWhiteSpace(c))
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .Prepend("(all)")
                  .ToList();

    private System.Timers.Timer? _perfTimer;

    public bool HasModSupport       => Plugin?.SupportsOxide == true
                                    || !string.IsNullOrEmpty(Plugin?.MinecraftFlavor)
                                    || HasThunderstore;
    public bool HasMinecraftSupport => !string.IsNullOrEmpty(Plugin?.MinecraftFlavor);

    // ── World import ──────────────────────────────────────────────────────────
    public bool HasWorldImport => Plugin is IWorldImportPlugin;
    public string WorldImportHelp => (Plugin as IWorldImportPlugin)?.WorldImportHelp ?? "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorldImportStatus))]
    private string _worldImportStatus = string.Empty;
    public bool HasWorldImportStatus => WorldImportStatus.Length > 0;

    [RelayCommand]
    private void ImportWorld()
    {
        if (Plugin is not IWorldImportPlugin import) return;
        if (!IsStopped || !Directory.Exists(Server.InstallPath))
        {
            WorldImportStatus = "❌ Install the server and stop it first.";
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Import world", Filter = import.WorldImportFilter };
        if (Directory.Exists(import.ClientSaveDirectory)) dlg.InitialDirectory = import.ClientSaveDirectory;
        if (dlg.ShowDialog() != true) return;
        try
        {
            WorldImportStatus = "✅ " + import.ImportWorld(Server, dlg.FileName);
            AppendLog("[WGS] " + WorldImportStatus[2..], ConsoleMessageType.System);
        }
        catch (Exception ex) { WorldImportStatus = "❌ " + ex.Message; }
    }

    // ── Thunderstore mods ─────────────────────────────────────────────────────
    public bool HasThunderstore => Plugin is IThunderstorePlugin;

    [ObservableProperty] private List<ThunderstoreMod> _thunderstoreMods = [];
    [ObservableProperty] private string _thunderstoreInput = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThunderstoreStatus))]
    private string _thunderstoreStatus = string.Empty;
    public bool HasThunderstoreStatus => ThunderstoreStatus.Length > 0;

    [RelayCommand]
    private async Task RefreshThunderstoreAsync()
    {
        try { ThunderstoreMods = await _backend.GetThunderstoreModsAsync(Server, checkUpdates: false); }
        catch (Exception ex) { ThunderstoreStatus = $"❌ {ex.Message}"; }
    }

    [RelayCommand]
    private Task CheckThunderstoreUpdatesAsync() => RunThunderstoreAsync(async _ =>
    {
        var mods = await _backend.GetThunderstoreModsAsync(Server, checkUpdates: true);
        ThunderstoreMods = mods;
        var count = mods.Count(m => m.HasUpdate);
        return [count == 0 ? "Everything is up to date." : $"{count} update(s) available — use 'Update all'."];
    }, refresh: false);

    [RelayCommand]
    private Task InstallThunderstoreAsync()
    {
        var input = ThunderstoreInput.Trim();
        if (input.Length == 0) return Task.CompletedTask;
        return RunThunderstoreAsync(async progress =>
        {
            var log = await _backend.InstallThunderstoreAsync(Server, input, progress);
            ThunderstoreInput = string.Empty;
            return log;
        });
    }

    [RelayCommand]
    private Task UpdateThunderstoreAsync() => RunThunderstoreAsync(progress => _backend.UpdateThunderstoreModsAsync(Server, progress));

    [RelayCommand]
    private Task ToggleThunderstoreModAsync(ThunderstoreMod? mod) => mod == null ? Task.CompletedTask
        : RunThunderstoreAsync(_ => _backend.SetThunderstoreModEnabledAsync(Server, mod.Id, !mod.Enabled));

    [RelayCommand]
    private Task RemoveThunderstoreModAsync(ThunderstoreMod? mod)
    {
        if (mod == null) return Task.CompletedTask;
        var answer = System.Windows.MessageBox.Show(
            $"Remove {mod.Id}?\n\nDependencies that only this mod needed are removed too. Config files are kept.",
            "Remove mod", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        return answer != System.Windows.MessageBoxResult.Yes ? Task.CompletedTask
            : RunThunderstoreAsync(_ => _backend.UninstallThunderstoreAsync(Server, mod.Id));
    }

    private async Task RunThunderstoreAsync(Func<IProgress<(int pct, string msg)>, Task<List<string>>> action, bool refresh = true)
    {
        if (ModBusy) return;
        ModBusy = true;
        ModStatusText = "Working...";
        ThunderstoreStatus = string.Empty;
        string result;
        try
        {
            var progress = new Progress<(int pct, string msg)>(x =>
            {
                if (ModBusy) ModStatusText = $"[{x.pct}%] {x.msg}";
            });
            var log = await action(progress);
            foreach (var line in log) AppendLog($"[Mods] {line}", ConsoleMessageType.System);
            result = log.Count > 12 ? string.Join("\n", log.Take(12)) + $"\n… {log.Count - 12} more line(s) in the console." : string.Join("\n", log);
        }
        catch (Exception ex)
        {
            AppendLog($"[Mods] ❌ {ex.Message}", ConsoleMessageType.Error);
            result = $"❌ {ex.Message}";
        }
        if (refresh) await RefreshThunderstoreAsync();
        ModBusy = false;
        ThunderstoreStatus = result;
    }

    // ── SourceMod plugin manager ──────────────────────────────────────────────
    public bool HasSourceModSupport => SourceModService.IsAvailable(Plugin, Server.InstallPath);

    [ObservableProperty] private List<SourceModPlugin> _sourceModActive   = [];
    [ObservableProperty] private List<SourceModPlugin> _sourceModDisabled = [];
    [ObservableProperty] private string _sourceModStatusText = string.Empty;

    [RelayCommand]
    private async Task RefreshSourceMod()
    {
        var (active, disabled) = await _backend.GetSourceModPluginsAsync(Server);
        SourceModActive   = active;
        SourceModDisabled = disabled;
        // Show which folder is being managed — makes a wrong/missing SourceMod location obvious.
        SourceModStatusText = $"{SourceModActive.Count} active · {SourceModDisabled.Count} disabled  —  {SourceModService.PluginsFolder(Plugin, Server.InstallPath)}";
    }

    [RelayCommand]
    private async Task DisableSourceModPlugin(SourceModPlugin? plugin)
    {
        if (plugin == null) return;
        try
        {
            await _backend.SetSourceModPluginEnabledAsync(Server, plugin.FileName, enabled: false);
            await RefreshSourceMod();
        }
        catch (Exception ex)
        {
            SourceModStatusText = $"Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task EnableSourceModPlugin(SourceModPlugin? plugin)
    {
        if (plugin == null) return;
        try
        {
            await _backend.SetSourceModPluginEnabledAsync(Server, plugin.FileName, enabled: true);
            await RefreshSourceMod();
        }
        catch (Exception ex)
        {
            SourceModStatusText = $"Error: {ex.Message}";
        }
    }

    public List<CpuCoreItem> CpuCores { get; }
    public string[] PriorityOptions { get; } = ["Normal", "AboveNormal", "High", "BelowNormal", "RealTime"];

    // ── Batch selection ───────────────────────────────────────────────────────
    [ObservableProperty] private bool _isBatchSelected;
    internal Action? BatchSelectionChanged { get; set; }
    partial void OnIsBatchSelectedChanged(bool _) => BatchSelectionChanged?.Invoke();

    public string StatusColor => Server.Status switch
    {
        ServerStatus.Running      => "#3FB950",
        ServerStatus.Starting     => "#58A6FF",
        ServerStatus.Stopping     => "#58A6FF",
        ServerStatus.Stopped      => "#8B949E",
        ServerStatus.Installing   => "#58A6FF",
        ServerStatus.Updating     => "#58A6FF",
        ServerStatus.Error        => "#F85149",
        ServerStatus.NotInstalled => "#8B949E",
        _                         => "#8B949E",
    };

    public bool IsRunning    => Server.Status == ServerStatus.Running;
    public bool IsStopped    => Server.Status is ServerStatus.Stopped or ServerStatus.NotInstalled;
    public bool CanStart     => Server.Status is ServerStatus.Stopped or ServerStatus.Error or ServerStatus.NotInstalled;
    public bool CanStop      => Server.Status is ServerStatus.Running or ServerStatus.Starting;
    public bool HasRcon          => Plugin?.HasRcon == true;
    public bool UseNativeConsole => Plugin?.UseNativeConsole == true;

    /// <summary>Shows the version card for any game where we can determine an installed build —
    /// FiveM/RedM's own tracking, or any Steam-installed game's SteamCMD app manifest.</summary>
    public bool ShowVersionInfo => Plugin != null && (Plugin.SupportsVersionCheck || Plugin.SteamAppId > 0);

    /// <summary>Only FiveM/RedM have an explicit "check for update" — for normal Steam games,
    /// clicking Install/Update already re-checks and updates every time, no separate step needed.</summary>
    public bool ShowUpdateCheckButton => Plugin?.SupportsVersionCheck == true;

    public string InstalledVersionText
    {
        get
        {
            if (Plugin == null) return "—";
            if (Plugin.SupportsVersionCheck)
                return Server.GameSpecificSettings.TryGetValue("installedBuild", out var b) && !string.IsNullOrEmpty(b)
                    ? b : "Not installed yet";
            return Plugin.GetSteamInstalledBuildId(Server) ?? "Not installed yet";
        }
    }

    [ObservableProperty] private string _updateCheckResult = string.Empty;

    [RelayCommand]
    private async Task CheckForGameUpdateAsync()
    {
        if (Plugin == null) return;
        UpdateCheckResult = "Checking...";
        var newer = await Plugin.CheckForUpdateAsync(Server);
        UpdateCheckResult = newer != null
            ? $"⬆️ Build {newer} available — click Update to install it"
            : "✅ Up to date";
    }

    // Games with no Steam store page at all get a bundled local logo where we have one (the
    // Minecraft family's own project logos — not Mojang's "MINECRAFT" trademark, which we
    // deliberately avoid using) — otherwise the generic placeholder.
    internal static readonly Dictionary<string, string> LocalGameImages = new()
    {
        ["minecraft"]          = "minecraft_paper.png",   // GameId "minecraft" actually runs PaperMC
        ["minecraft_paper"]    = "minecraft_paper_logo.jpg",
        ["minecraft_spigot"]   = "minecraft_spigot.png",
        ["minecraft_forge"]    = "minecraft_forge.png",
        ["minecraft_fabric"]   = "minecraft_fabric.png",
        ["minecraft_bedrock"]  = "minecraft_bedrock.png",
    };

    private string CustomImagePath => Path.Combine(
        _config.AppDataPath, "server_images", Server.Id + ".png");

    public bool HasCustomImage => File.Exists(CustomImagePath);

    public string GameImageUrl => HasCustomImage ? CustomImagePath : ResolveGameImageUrl(Plugin);

    // Shared with RemoteServerViewModel, which has no concept of a locally-stored custom image
    // (that lives in this machine's AppDataPath, not the remote one's).
    internal static string FormatByteSize(long bytes) => bytes >= 1024 * 1024 * 1024
        ? $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
        : $"{bytes / (1024.0 * 1024):F1} MB";

    internal static string ResolveGameImageUrl(IGamePlugin? plugin)
    {
        if (plugin?.GameStoreAppId > 0)
            return $"https://cdn.akamai.steamstatic.com/steam/apps/{plugin.GameStoreAppId}/capsule_sm_120.jpg";
        if (plugin != null && LocalGameImages.TryGetValue(plugin.GameId, out var localImage))
            return $"pack://application:,,,/{localImage}";
        return "pack://application:,,,/no_image.png";
    }

    [RelayCommand]
    private void PickCustomImage()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title  = "Select server image (recommended: 300×110 px landscape)",
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.webp",
        };
        if (dlg.ShowDialog() != true) return;
        var dir = Path.GetDirectoryName(CustomImagePath)!;
        Directory.CreateDirectory(dir);
        File.Copy(dlg.FileName, CustomImagePath, overwrite: true);
        OnPropertyChanged(nameof(GameImageUrl));
        OnPropertyChanged(nameof(HasCustomImage));
    }

    [RelayCommand]
    private void RemoveCustomImage()
    {
        if (File.Exists(CustomImagePath)) File.Delete(CustomImagePath);
        OnPropertyChanged(nameof(GameImageUrl));
        OnPropertyChanged(nameof(HasCustomImage));
    }

    internal void CopyCustomImageTo(string targetServerId)
    {
        if (!HasCustomImage) return;
        var targetDir  = Path.Combine(_config.AppDataPath, "server_images");
        Directory.CreateDirectory(targetDir);
        File.Copy(CustomImagePath, Path.Combine(targetDir, targetServerId + ".png"), overwrite: true);
    }
    /// <summary>True when the servers are run by the background service instead of this window.</summary>
    private bool ServiceMode => _backend is RemoteServerBackend;

    public string UptimeText => ServiceMode
        ? (Server.Status == ServerStatus.Running && _serviceUptime != null ? _serviceUptime : "--:--:--")
        : _manager.GetInstance(Server.Id)?.Uptime is TimeSpan t && t > TimeSpan.Zero
        ? $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}"
        : "--:--:--";

    /// <summary>The game server's Windows process ID while it runs (the "PID" column of Task Manager's
    /// Details tab), so it can be found there, in Resource Monitor or in a firewall log.</summary>
    public string PidText
    {
        get
        {
            if (Server.Status != ServerStatus.Running) return "";
            int pid = ServiceMode ? _servicePerfPid : (_manager.GetInstance(Server.Id)?.Process?.Id ?? 0);
            if (pid <= 0) pid = Server.RunningPid;
            return pid > 0 ? pid.ToString() : "";
        }
    }

    public string DailyRestartTimeText
    {
        get => Server.DailyRestartTime.ToString(@"hh\:mm");
        set
        {
            if (TimeSpan.TryParseExact(value, @"hh\:mm", null, out var ts))
                Server.DailyRestartTime = ts;
        }
    }

    // ── Kaistaseuranta ────────────────────────────────────────────────────────

    [ObservableProperty] private string _netIn          = "—";
    [ObservableProperty] private string _netOut         = "—";
    [ObservableProperty] private int    _connectionCount = 0;
    [ObservableProperty] private System.Windows.Media.PointCollection _netInPoints  = new();
    [ObservableProperty] private System.Windows.Media.PointCollection _netOutPoints = new();

    public bool HasNetworkStats => _network.GetServerStats(Server.Id) != null;

    // Sparkline geometry, matches the web dashboard's mini CPU sparkline (100x28 viewbox).
    private const double SparkW = 100, SparkH = 28;

    private static System.Windows.Media.PointCollection BuildSparkline(IReadOnlyCollection<double> history, double scaleMax)
    {
        var pts = new System.Windows.Media.PointCollection();
        if (history.Count < 2 || scaleMax <= 0) return pts;
        var n = history.Count;
        var i = 0;
        foreach (var v in history)
        {
            var x = i / (double)(n - 1) * SparkW;
            var y = SparkH - Math.Clamp(v / scaleMax, 0, 1) * SparkH;
            pts.Add(new System.Windows.Point(x, y));
            i++;
        }
        return pts;
    }

    private void OnServerStatsUpdated(string serverId)
    {
        if (serverId != Server.Id) return;
        var stats = _network.GetServerStats(serverId);
        if (stats == null) return;

        // Shared scale so both lines are visually comparable, with headroom above the peak.
        var scaleMax = Math.Max(1, Math.Max(
            stats.HistoryIn.DefaultIfEmpty(0).Max(),
            stats.HistoryOut.DefaultIfEmpty(0).Max())) * 1.15;

        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            NetIn           = NetworkMonitorService.FormatSpeed(stats.BytesInPerSec);
            NetOut          = NetworkMonitorService.FormatSpeed(stats.BytesOutPerSec);
            ConnectionCount = stats.ConnectionCount;
            NetInPoints     = BuildSparkline(stats.HistoryIn,  scaleMax);
            NetOutPoints    = BuildSparkline(stats.HistoryOut, scaleMax);
        });
    }

    public ObservableCollection<ConsoleMessage> FilteredLog
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ConsoleFilter)) return Log;
            var filter = ConsoleFilter.ToLowerInvariant();
            return new ObservableCollection<ConsoleMessage>(
                Log.Where(m => m.Text.Contains(filter, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public ServerViewModel(GameServer server, IServerBackend backend, ServerManagerService manager, SteamCmdService steamCmd,
        BackupService backup, NotificationService notifications, PerformanceMonitorService perfMonitor,
        ConfigService config, ModManagerService mods,
        SourceModService sourceMod,
        ConfigEditorService configEditor, PlayerStatsService playerStats,
        PerfHistoryService perfHistory, SteamWorkshopService workshop, WorkshopDbService workshopDb,
        TemplateService templates, ScheduledTaskService scheduler, NetworkMonitorService network,
        GroupBanListService groupBans, ServerHygieneService hygiene,
        ConfigPresetService presets, WakeOnDemandService wakeService)
    {
        Server         = server;
        Plugin         = GameRegistry.Get(server.GameId);
        _backend       = backend;
        _manager       = manager;
        _steamCmd      = steamCmd;
        _backup        = backup;
        _notifications = notifications;
        _perfMonitor   = perfMonitor;
        _config        = config;
        _mods          = mods;
        _sourceMod     = sourceMod;
        _configEditor  = configEditor;
        _playerStats   = playerStats;
        _perfHistory   = perfHistory;
        _workshop      = workshop;
        _workshopDb    = workshopDb;
        _templates     = templates;
        _scheduler     = scheduler;
        _network       = network;
        _groupBans     = groupBans;
        _hygiene       = hygiene;
        _presets       = presets;
        _wakeService   = wakeService;
        AvailablePresets = _presets.GetPresetsForGame(server.GameId);
        SelectedPreset   = AvailablePresets.FirstOrDefault();

        _network.ServerStatsUpdated += OnServerStatsUpdated;
        FileBrowser.Initialize(server.InstallPath);

        _manager.LogReceived      += OnLogReceived;
        _manager.StatusChanged    += OnStatusChanged;
        _manager.CrashLimitReached += OnCrashLimitReached;
        _manager.PortsReassigned  += OnPortsReassigned;
        _steamCmd.OutputReceived  += OnSteamOutput;
        _steamCmd.ProgressChanged += OnSteamProgress;

        // Build CPU core checkboxes
        var coreCount = Environment.ProcessorCount;
        CpuCores = Enumerable.Range(0, coreCount).Select(i =>
        {
            var bit = 1L << i;
            var enabled = Server.CpuAffinityMask == 0 || (Server.CpuAffinityMask & bit) != 0;
            return new CpuCoreItem(i, enabled);
        }).ToList();

        foreach (var item in CpuCores)
        {
            item.Changed += () =>
            {
                long mask = 0;
                foreach (var c in CpuCores)
                    if (c.IsEnabled) mask |= (1L << c.Index);
                // If all cores selected, store 0 (= no restriction)
                Server.CpuAffinityMask = mask == ((1L << coreCount) - 1) ? 0 : mask;
            };
        }

        _maxRamMb = Server.MaxRamMb; // initialize without triggering OnMaxRamMbChanged
        _wakeOnDemand = Server.WakeOnDemand;
        _wakeOnDemandPortTrigger = Server.WakeOnDemandPortTrigger;
        _shutDownWhenEmpty = Server.ShutDownWhenEmpty;
        _backupRetention   = Server.BackupRetention;
        _backupMaxAgeDays  = Server.BackupMaxAgeDays;
        _useIncrementalBackups = Server.UseIncrementalBackups;
        _fullBackupEveryN  = Server.FullBackupEveryN;
        foreach (var qc in Server.QuickCommands) QuickCommands.Add(qc);
        foreach (var r in Server.LogWatchRules)  LogWatchRules.Add(r);
        if (HasThunderstore) _ = RefreshThunderstoreAsync();

        PluginFields = Plugin?.GetConfigFields()
            .Where(f => f.Key is not ("serverName" or "maxPlayers" or "serverPass"))
            .Select(f => new PluginFieldVm(server, f))
            .ToList() ?? [];

        RefreshStatus();
        RefreshBackups();

        // If the server was already running when this ViewModel was created (e.g. reattached
        // to a process that survived a WGS restart), the StatusChanged(Running) event already
        // fired before we subscribed to it. Start monitoring directly in that case.
        if (IsRunning)
        {
            StartPerfMonitoring();
            StartPlayerRefresh();
            StartUpdateTimer();
        }
    }

    // ── Start / Stop / Restart ──────────────────────────────────────────────

    [RelayCommand]
    private async Task StartAsync()
    {
        // Mirrors the condition LocalServerBackend.StartAsync uses to decide whether it runs an
        // update before actually starting — IsInstalling drives the Install/Update button's
        // enabled state and progress overlay (ServerDetailView.xaml), so it needs to be set here
        // too, not just inside InstallAsync(), otherwise a Start that triggers an auto-update
        // leaves the button clickable and a second concurrent SteamCMD run becomes possible.
        var willAutoUpdate = (Server.UpdateOnStart || Server.AutoUpdate) && Plugin?.SteamAppId > 0;
        if (willAutoUpdate) IsInstalling = true;
        try
        {
            await _backend.StartAsync(Server, new Progress<string>(msg => AppendLog(msg, ConsoleMessageType.System)));
            RefreshBackups();
            // StartPerfMonitoring() and StartUpdateTimer() are called from OnStatusChanged(Running)
        }
        catch (FileNotFoundException ex)
        {
            AppendLog(ExecutableNotFoundHint(), ConsoleMessageType.Error);
            AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error);
        }
        catch (InvalidOperationException ex)
        {
            AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error);
        }
        catch (Exception ex)
        {
            AppendLog("[ERR] Unexpected error: " + ex.Message, ConsoleMessageType.Error);
        }
        finally
        {
            if (willAutoUpdate) IsInstalling = false;
        }
    }

    /// <summary>
    /// The generic "reinstall the game" remediation is actively misleading for Java-based
    /// (Minecraft-family) servers, where a missing executable almost always means the configured
    /// "Java executable" path is wrong or no longer exists — not that the server itself failed to
    /// install (see Discord report from DatBrokeBoi: NeoForge installed successfully, then Start
    /// failed with this exact message because of an unrelated setting).
    /// </summary>
    private string ExecutableNotFoundHint() => Plugin?.EngineFamily == MinecraftRcon.Family
        ? "[ERR] Server executable not found. This usually means the \"Java executable\" setting points to a path that doesn't exist — clear it to use the system default, or fix the path. (If Java itself isn't installed, install it first.)"
        : "[ERR] Server executable not found. Try clicking Install/Update again — if that doesn't help, check the Files tab to confirm the game actually downloaded, or check Settings → Install Path.";

    [RelayCommand]
    private async Task StopAsync()
    {
        try
        {
            StopUpdateTimer();
            await _backend.StopAsync(Server, new Progress<string>(msg => AppendLog(msg, ConsoleMessageType.System)));
            RefreshBackups();
            // StopPerfMonitoring() called from OnStatusChanged(Stopped)
        }
        catch (Exception ex) { AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error); }
    }

    [RelayCommand]
    private async Task KillAsync()
    {
        var confirm = WpfMsgBox.Show(
            "This will forcibly kill the server process immediately — the game will not save. Continue?",
            "Kill Process", WpfMsgBoxButton.YesNo, WpfMsgBoxImage.Warning);
        if (confirm != WpfMsgBoxResult.Yes) return;
        try
        {
            await _backend.KillAsync(Server);
            AppendLog("[WGS] Process killed.", ConsoleMessageType.System);
            StopPerfMonitoring();
        }
        catch (Exception ex) { AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error); }
    }

    [RelayCommand]
    private void ShowWindow() => _manager.ShowWindow(Server);

    [RelayCommand]
    private async Task RestartAsync()
    {
        AppendLog("[WGS] " + Loc.StatusStopping, ConsoleMessageType.System);
        await StopAsync();
        await Task.Delay(1000);
        await _manager.WaitForPortsFreeAsync(Server);
        await StartAsync();
    }

    // ── Install / Update ────────────────────────────────────────────────────

    [RelayCommand]
    private Task InstallAsync() => RunInstallAsync(validate: false);

    /// <summary>Shown for games installed through SteamCMD.</summary>
    public bool CanValidate => Plugin?.SteamAppId > 0;

    [RelayCommand]
    private async Task ValidateAsync()
    {
        if (Plugin == null || IsInstalling) return;
        var answer = System.Windows.MessageBox.Show(
            "Validate checks every game file against Steam and downloads again the ones that are missing or damaged. "
            + "Use it when the server won't start after an update or crashes on startup.\n\n"
            + "Saves and settings files the server creates itself are not touched. A file that came with the game and "
            + "was edited by hand (for example a default settings file inside the game folder) is put back to the original.\n\n"
            + (IsRunning ? "The server is stopped first and started again afterwards.\n\n" : "")
            + "Validate now?",
            "Validate game files", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        await RunValidateAsync();
    }

    /// <summary>Fills this (new, empty) server from a backup of <paramref name="source"/> — see
    /// MainViewModel.RestoreBackupAsNewServer. Progress shows in this server's console.</summary>
    public async Task RunRestoreFromBackupAsync(GameServer source, BackupEntry entry)
    {
        IsInstalling = true;
        AppendLog($"[Restore] Making this server from the backup of \"{source.DisplayName}\" taken {entry.CreatedAt:dd.MM.yyyy HH:mm}.", ConsoleMessageType.System);
        try
        {
            await _backend.RestoreBackupAsNewAsync(source, Path.GetFileName(entry.FilePath), Server, new Progress<string>(msg =>
            {
                AppendLog(msg, ConsoleMessageType.System);
                RefreshStatus();
            }));
            if (Server.Status == ServerStatus.NotInstalled) Server.Status = ServerStatus.Stopped;
        }
        catch (Exception ex) { AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error); }
        finally
        {
            IsInstalling = false;
            RefreshStatus();
            OnPropertyChanged(nameof(InstalledVersionText));
        }
    }

    /// <summary>Validate without asking (dashboard / API callers already chose it).</summary>
    public Task RunValidateAsync() => RunInstallAsync(validate: true);

    private async Task RunInstallAsync(bool validate)
    {
        if (Plugin == null) return;
        IsInstalling = true;
        try
        {
            // Backend handles the full flow (stop-if-running/SteamCMD-or-manual-download/plugin
            // PostInstall-PostUpdate/restart-if-was-running) — see LocalServerBackend.InstallAsync.
            // The log callback also re-raises RefreshStatus() on every line, since Server.Status
            // is mutated deep inside that call (same GameServer instance, no INPC on the model
            // itself) and the status badge needs to track it live, not just once at the end.
            var progress = new Progress<string>(msg =>
            {
                AppendLog(msg, ConsoleMessageType.System);
                RefreshStatus();
            });
            if (validate) await _backend.ValidateAsync(Server, progress);
            else          await _backend.InstallAsync(Server, progress);
            OnPropertyChanged(nameof(InstalledVersionText));
        }
        catch (FileNotFoundException ex)
        {
            AppendLog(ExecutableNotFoundHint(), ConsoleMessageType.Error);
            AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error);
        }
        catch (InvalidOperationException ex)
        {
            AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error);
        }
        catch (Exception ex)
        {
            AppendLog("[ERR] Unexpected error: " + ex.Message, ConsoleMessageType.Error);
        }
        finally
        {
            IsInstalling = false;
            RefreshStatus();
            RefreshBackups();
        }
    }

    [RelayCommand]
    private async Task UpdateAsync()
    {
        AppendLog("[WGS] " + Loc.StatusUpdating, ConsoleMessageType.System);
        await InstallAsync();
    }

    // ── Console ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task SendConsoleCommandAsync()
    {
        if (string.IsNullOrWhiteSpace(ConsoleInput)) return;
        var cmd = ConsoleInput;
        ConsoleInput = string.Empty;
        await RunCommandTextAsync(cmd);
    }

    [RelayCommand]
    private async Task RunQuickCommandAsync(QuickCommand? qc)
    {
        if (qc == null || string.IsNullOrWhiteSpace(qc.Command)) return;
        await RunCommandTextAsync(qc.Command);
    }

    private async Task RunCommandTextAsync(string cmd)
    {
        AppendLog("> " + cmd, ConsoleMessageType.Input);

        if (RconConnected)
        {
            await _rconLock.WaitAsync();
            try
            {
                if (_rcon != null)
                {
                    var resp = await _rcon.SendCommandAsync(cmd);
                    if (!string.IsNullOrEmpty(resp))
                        AppendLog(resp, ConsoleMessageType.Info);
                    if (!_rcon.IsConnected) RconConnected = false;
                }
            }
            finally { _rconLock.Release(); }
        }
        else
        {
            await _backend.SendConsoleCommandAsync(Server.Id, cmd);
        }
    }

    [RelayCommand]
    private void ClearConsole() => Log.Clear();

    // The console renders each line as a TextBlock (needed for per-message-type colour
    // coding), and plain TextBlocks don't support text selection in WPF — copying the visible
    // (filtered) log to the clipboard is the simplest way to let someone grab an error to report
    // without having to touch the rendering.
    [RelayCommand]
    private void CopyConsole()
    {
        var text = string.Join(Environment.NewLine, FilteredLog.Select(m => $"{m.FormattedTime}  {m.Text}"));
        try { System.Windows.Clipboard.SetText(text); }
        catch { /* clipboard can be locked by another app — nothing useful to surface here */ }
    }

    // Needed to configure per-server Discord/web-dashboard access restrictions, which reference
    // servers by this ID — otherwise it's not shown anywhere in the UI.
    [RelayCommand]
    private void CopyServerId()
    {
        try { System.Windows.Clipboard.SetText(Server.Id); }
        catch { /* clipboard can be locked by another app — nothing useful to surface here */ }
    }

    // ── Quick commands ───────────────────────────────────────────────────────

    [ObservableProperty] private string _newQuickCommandLabel   = string.Empty;
    [ObservableProperty] private string _newQuickCommandCommand = string.Empty;
    public ObservableCollection<QuickCommand> QuickCommands { get; } = [];

    [RelayCommand]
    private async Task AddQuickCommand()
    {
        if (string.IsNullOrWhiteSpace(NewQuickCommandLabel) || string.IsNullOrWhiteSpace(NewQuickCommandCommand)) return;
        var qc = new QuickCommand { Label = NewQuickCommandLabel, Command = NewQuickCommandCommand };
        QuickCommands.Add(qc);
        await _backend.AddQuickCommandAsync(Server, qc);
        NewQuickCommandLabel   = string.Empty;
        NewQuickCommandCommand = string.Empty;
    }

    [RelayCommand]
    private async Task RemoveQuickCommand(QuickCommand? qc)
    {
        if (qc == null) return;
        QuickCommands.Remove(qc);
        await _backend.RemoveQuickCommandAsync(Server, qc);
    }

    partial void OnConsoleFilterChanged(string value) => OnPropertyChanged(nameof(FilteredLog));

    // ── Log Watcher rules ────────────────────────────────────────────────────

    [ObservableProperty] private string _newWatchKeyword    = string.Empty;
    [ObservableProperty] private Models.LogWatchAction _newWatchAction = Models.LogWatchAction.Notify;
    [ObservableProperty] private string _newWatchRcon       = string.Empty;
    [ObservableProperty] private int    _newWatchCooldown   = 5;

    public Models.LogWatchAction[] LogWatchActions { get; } = Enum.GetValues<Models.LogWatchAction>();
    public ObservableCollection<Models.LogWatchRule> LogWatchRules { get; } = [];

    [RelayCommand]
    private async Task AddLogWatchRule()
    {
        if (string.IsNullOrWhiteSpace(NewWatchKeyword)) return;
        var rule = new Models.LogWatchRule
        {
            Keyword     = NewWatchKeyword,
            Action      = NewWatchAction,
            RconCommand = NewWatchRcon,
            CooldownMin = Math.Max(0, NewWatchCooldown),
            Enabled     = true
        };
        LogWatchRules.Add(rule);
        await _backend.AddLogWatchRuleAsync(Server, rule);
        NewWatchKeyword  = string.Empty;
        NewWatchRcon     = string.Empty;
        NewWatchCooldown = 5;
    }

    [RelayCommand]
    private async Task RemoveLogWatchRule(Models.LogWatchRule? rule)
    {
        if (rule == null) return;
        LogWatchRules.Remove(rule);
        await _backend.RemoveLogWatchRuleAsync(Server, rule);
    }

    // ── RCON ─────────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task ConnectRconAsync()
    {
        // Swap in a fresh RconService under lock so SendConsoleCommandAsync never sees a half-constructed state
        var engineFamily = Plugin?.EngineFamily ?? "";
        var protocol = RconService.ProtocolFor(Plugin, Server);

        RconService newRcon;
        await _rconLock.WaitAsync();
        try
        {
            _rcon?.Dispose();
            _rcon = new RconService(protocol);
            newRcon = _rcon;
        }
        finally { _rconLock.Release(); }

        var ip = string.IsNullOrEmpty(Server.ServerIp) || Server.ServerIp == "0.0.0.0" ? "127.0.0.1" : Server.ServerIp;
        // FiveM: rcon is on the game port. BattlEye: dedicated RCON port (default 19999). Source: RconPort.
        var port = engineFamily switch
        {
            "fivem"    => Server.ServerPort,
            "battleye" => Server.RconPort > 0 ? Server.RconPort : 19999,
            _          => Plugin?.GetRconPort(Server) ?? (Server.RconPort > 0 ? Server.RconPort : Server.ServerPort + 10),
        };
        var ok   = await newRcon.ConnectAsync(ip, port, Plugin?.GetRconPassword(Server) ?? Server.RconPassword);

        RconConnected = ok;
        AppendLog(ok ? "[RCON] " + Loc.RconConnectedMsg : "[RCON] " + Loc.RconFailedMsg,
            ok ? ConsoleMessageType.System : ConsoleMessageType.Error);

        if (ok)
        {
            // BattlEye: the background receive loop is started inside ConnectAsync via Task.Run,
            // which is not guaranteed to be listening before the first command is sent.
            // A short delay lets the loop start and lets the server settle after login.
            if (engineFamily == "battleye")
                await Task.Delay(500);
            _ = FetchOnlinePlayersAsync();
        }
    }

    [RelayCommand]
    private async Task DisconnectRconAsync()
    {
        await _rconLock.WaitAsync();
        try
        {
            _rcon?.Dispose();
            _rcon = null;
        }
        finally { _rconLock.Release(); }

        RconConnected = false;
        AppendLog("[RCON] " + Loc.RconDisconnectedMsg, ConsoleMessageType.System);
    }

    // ── Backups ──────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task CreateBackupAsync()
    {
        try
        {
            AppendLog("[Backup] " + Loc.BackupCreating, ConsoleMessageType.System);
            var entry = await _backend.CreateBackupAsync(Server);
            AppendLog($"[Backup] {Loc.BackupDone}: {entry.SizeText}", ConsoleMessageType.System);
            await _notifications.NotifyAsync($"💾 {Server.DisplayName} {Loc.BackupDone}", entry.SizeText, "#D29922");
            RefreshBackups();
        }
        catch (Exception ex) { AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error); }
    }

    [RelayCommand]
    private void CleanupBackupsNow()
    {
        var toDelete = _backup.GetBackupsToDelete(Server, Server.BackupRetention);
        if (toDelete.Count == 0)
        {
            WpfMsgBox.Show("No backups currently match the retention/age limits — nothing to delete.",
                "Clean up backups", WpfMsgBoxButton.OK, WpfMsgBoxImage.Information);
            return;
        }

        var totalSize = toDelete.Sum(b => b.SizeBytes);
        var sizeText  = FormatByteSize(totalSize);

        var result = WpfMsgBox.Show(
            $"This will permanently delete {toDelete.Count} backup(s) totaling {sizeText}, based on the current " +
            $"\"Keep at most {Server.BackupRetention}\" / \"older than {Server.BackupMaxAgeDays} days\" settings.\n\n" +
            "This cannot be undone. Continue?",
            "Clean up backups", WpfMsgBoxButton.YesNo, WpfMsgBoxImage.Warning);
        if (result != WpfMsgBoxResult.Yes) return;

        foreach (var b in toDelete)
            _backup.DeleteBackup(b.FilePath);

        AppendLog($"[Backup] Cleaned up {toDelete.Count} old backup(s) ({sizeText}).", ConsoleMessageType.System);
        RefreshBackups();
    }

    [RelayCommand]
    private async Task RestoreBackupAsync(BackupEntry? entry)
    {
        if (entry == null) return;
        if (IsRunning)
        {
            AppendLog("[ERR] " + Loc.RestoreStopFirst, ConsoleMessageType.Error);
            return;
        }
        AppendLog($"[Restore] {Loc.RestoreStarting} {entry.CreatedAt:dd.MM.yyyy HH:mm}...", ConsoleMessageType.System);
        // IServerBackend's backup methods take a bare filename (resolved server-side within the
        // server's own backup folder) rather than a full path — see LocalServerBackend.ResolveBackupPath.
        try
        {
            await _backend.RestoreBackupAsync(Server, Path.GetFileName(entry.FilePath));
            AppendLog("[Restore] " + Loc.RestoreDone, ConsoleMessageType.System);
        }
        catch (Exception ex) { AppendLog("[ERR] " + ex.Message, ConsoleMessageType.Error); }
    }

    [RelayCommand]
    private async Task DeleteBackup(BackupEntry? entry)
    {
        if (entry == null) return;
        await _backend.DeleteBackupAsync(Server, Path.GetFileName(entry.FilePath));
        RefreshBackups();
    }

    [RelayCommand]
    private void ToggleFavoriteBackup(BackupEntry? entry)
    {
        if (entry == null) return;
        _backup.SetFavorite(entry.FilePath, !entry.IsFavorite);
        RefreshBackups();
    }

    public void RefreshBackups()
    {
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            Backups.Clear();
            foreach (var b in _backup.GetBackupsForServer(Server))
                Backups.Add(b);
        });
    }

    // ── Port check ───────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task CheckPortsAsync()
    {
        AppendLog("[Ports] " + Loc.PortChecking, ConsoleMessageType.System);
        var results = PortCheckerService.CheckServerPorts(Server);
        foreach (var r in results)
            AppendLog($"[Ports] {r.Message}", r.IsAvailable ? ConsoleMessageType.System : ConsoleMessageType.Warning);

        var extIp = await PortCheckerService.GetExternalIpAsync();
        if (extIp != null)
            AppendLog($"[Ports] {Loc.ExternalIp}: {extIp}", ConsoleMessageType.System);
    }

    // ── Open folder ──────────────────────────────────────────────────────────

    [RelayCommand]
    private void OpenInstallFolder()
    {
        if (System.IO.Directory.Exists(Server.InstallPath))
            System.Diagnostics.Process.Start("explorer.exe", Server.InstallPath);
    }

    // ── Config Presets ───────────────────────────────────────────────────────
    // AvailablePresets/SelectedPreset are populated once in the constructor (mirrors the two lines
    // below) — no refresh button exists in ServerDetailView.xaml's Config Presets card, so nothing
    // re-populates them after that.

    [RelayCommand]
    private async Task ApplyPreset()
    {
        if (SelectedPreset == null) return;

        var result = WpfMsgBox.Show(
            $"Apply preset \"{SelectedPreset.Name}\" to server \"{Server.DisplayName}\"?\n\n" +
            $"{SelectedPreset.Description}\n\n" +
            "A backup of the original config file will be created automatically.",
            "Apply Config Preset",
            WpfMsgBoxButton.YesNo,
            WpfMsgBoxImage.Question);

        if (result != WpfMsgBoxResult.Yes) return;

        var backup = await _backend.ApplyPresetAsync(Server, SelectedPreset);
        if (backup == null)
        {
            AppendLog($"[WGS] ⚠ Config file not found: {SelectedPreset.ConfigFile}", ConsoleMessageType.Warning);
            return;
        }

        AppendLog($"[WGS] ✔ Preset \"{SelectedPreset.Name}\" applied. Backup: {System.IO.Path.GetFileName(backup)}", ConsoleMessageType.System);
    }

    // ── Auto Update timer ────────────────────────────────────────────────────

    private void StartUpdateTimer()
    {
        StopUpdateTimer();
        if (ServiceMode) return; // the service runs the periodic update
        if (!Server.AutoUpdate || Plugin?.SteamAppId == 0) return;

        int intervalMin = Server.AutoUpdateIntervalMin > 0 ? Server.AutoUpdateIntervalMin : 30;
        _updateTimer = new System.Timers.Timer(intervalMin * 60_000);
        _updateTimer.Elapsed += async (_, _) => await RunPeriodicUpdateAsync();
        _updateTimer.AutoReset = true;
        _updateTimer.Start();
        AppendLog($"[AutoUpdate] Scheduled — checking every {intervalMin} min", ConsoleMessageType.System);
    }

    /// <summary>True only when the player count is known and zero (an unreachable query counts as "not empty").</summary>
    private bool ServerIsEmptyForUpdate() => !Server.PlayerCountUnknown && Server.CurrentPlayers == 0;

    // ── An update waiting for the server to empty ────────────────────────────
    private System.Timers.Timer? _pendingUpdateTimer;
    private DateTime _lastPlayerNotice;

    private async Task WaitForEmptyServerAsync()
    {
        if (_pendingUpdateTimer == null)
        {
            _pendingUpdateTimer = new System.Timers.Timer(PendingUpdate.RecheckSeconds * 1000) { AutoReset = true };
            _pendingUpdateTimer.Elapsed += async (_, _) =>
            {
                try
                {
                    if (!IsRunning || !Server.AutoUpdate || !Server.UpdateOnlyWhenEmpty) { StopPendingUpdateTimer(); return; }
                    if (ServerIsEmptyForUpdate()) { StopPendingUpdateTimer(); await RunPeriodicUpdateAsync(); }
                    else await AnnouncePendingUpdateAsync();
                }
                catch (Exception ex) { AppendLog($"[AutoUpdate] ⚠ {ex.Message}", ConsoleMessageType.Warning); }
            };
            _pendingUpdateTimer.Start();
        }
        await AnnouncePendingUpdateAsync();
    }

    private async Task AnnouncePendingUpdateAsync()
    {
        if (!Server.AnnouncePendingUpdate || DateTime.UtcNow - _lastPlayerNotice < PendingUpdate.NoticeRepeat) return;
        _lastPlayerNotice = DateTime.UtcNow;
        await _manager.WarnPlayersAsync(Server, PendingUpdate.PlayerNotice);
    }

    private void StopPendingUpdateTimer()
    {
        _pendingUpdateTimer?.Stop();
        _pendingUpdateTimer?.Dispose();
        _pendingUpdateTimer = null;
    }

    private void StopUpdateTimer()
    {
        StopPendingUpdateTimer();
        _updateTimer?.Stop();
        _updateTimer?.Dispose();
        _updateTimer = null;
    }

    private async Task RunPeriodicUpdateAsync()
    {
        if (!IsRunning) return; // server was stopped manually
        if (_periodicUpdateBusy) return;
        _periodicUpdateBusy = true;
        try { await RunPeriodicUpdateCoreAsync(); }
        finally { _periodicUpdateBusy = false; }
    }

    private bool _periodicUpdateBusy;
    private string? _lastUpdateNotice;   // so "waiting for players to leave" etc. is logged once, not every interval

    private void LogUpdateNotice(string text, ConsoleMessageType type = ConsoleMessageType.System)
    {
        if (_lastUpdateNotice == text) return;
        _lastUpdateNotice = text;
        AppendLog(text, type);
    }

    private async Task RunPeriodicUpdateCoreAsync()
    {
        AppendLog("[AutoUpdate] Checking for updates...", ConsoleMessageType.System);

        // Only restart when Steam really has a newer build than the installed one; before this check the server was
        // stopped and restarted on every interval whether an update existed or not.
        var plugin = Plugin;
        if (plugin == null) return;
        var branch = Server.GameSpecificSettings.TryGetValue("steamBranch", out var b) && !string.IsNullOrWhiteSpace(b)
            ? b : plugin.SteamBranch;
        var installed = plugin.GetSteamInstalledBuildId(Server);
        var latest    = await _steamCmd.GetLatestBuildIdAsync(plugin.SteamAppId, branch,
                            plugin.RequiresSteamLogin ? _config.SteamLogin : null);
        var mods = new List<ModAutoUpdate.Pending>();
        var modCheckFailed = false;
        if (Server.AutoUpdateMods && ModAutoUpdate.IsSupported(plugin))
        {
            try { mods = await ModAutoUpdate.CheckAsync(Server); }
            catch (Exception ex)
            {
                modCheckFailed = true;
                LogUpdateNotice($"[AutoUpdate] ⚠ Could not check mod updates: {ex.Message}", ConsoleMessageType.Warning);
            }
        }
        if (latest == null && mods.Count == 0)
        {
            LogUpdateNotice("[AutoUpdate] ⚠ Could not read the latest build from Steam — skipping this check, the server keeps running.", ConsoleMessageType.Warning);
            return;
        }
        var gameUpdate = latest != null && !(installed != null && installed == latest);
        if (gameUpdate && UpdateGuard.IsBlocked(Server.Id, latest))
        {
            // The last attempt at this very build did not take; do not stop the server again for it.
            gameUpdate = false;
            if (mods.Count == 0)
            {
                if (modCheckFailed) return;
                StopPendingUpdateTimer();
                LogUpdateNotice($"[AutoUpdate] ⚠ Build {latest} did not install last time (installed: {installed ?? "unknown"}) — not trying it again automatically. Use Update or Validate by hand.", ConsoleMessageType.Warning);
                return;
            }
        }
        else if (!gameUpdate) UpdateGuard.Clear(Server.Id);
        if (!gameUpdate && mods.Count == 0)
        {
            if (modCheckFailed) return;   // do not forget an update that may be waiting
            StopPendingUpdateTimer();
            LogUpdateNotice($"[AutoUpdate] Up to date (build {installed}).");
            return;
        }
        if (!IsRunning) return;
        var what = string.Join("; ", new[]
        {
            gameUpdate ? $"build {installed ?? "unknown"} → {latest}" : null,
            mods.Count > 0 ? $"mods: {ModAutoUpdate.Describe(mods)}" : null,
        }.Where(x => x != null));

        if (Server.UpdateOnlyWhenEmpty && !ServerIsEmptyForUpdate())
        {
            LogUpdateNotice(Server.PlayerCountUnknown
                ? $"[AutoUpdate] Update available ({what}) — waiting: WGS cannot read this server's player count right now, so it can't tell whether the server is empty."
                : $"[AutoUpdate] Update available ({what}) — waiting until the server is empty.");
            await WaitForEmptyServerAsync();
            return;
        }
        StopPendingUpdateTimer();
        _lastPlayerNotice = default;
        _lastUpdateNotice = null;
        AppendLog($"[AutoUpdate] Update available ({what}).", ConsoleMessageType.System);

        bool wasAutoRestart = Server.AutoRestart;
        try
        {
            // Temporarily disable AutoRestart so we don't get an auto-restart
            // during the stop → update → start cycle
            Server.AutoRestart = false;
            if (!Server.UpdateOnlyWhenEmpty)
            {
                await _manager.WarnPlayersAsync(Server, "Server restarting for an update in 1 minute");
                await Task.Delay(60_000);
            }
            else if (!ServerIsEmptyForUpdate())
            {
                // someone joined between the check and now — try again next interval
                Server.AutoRestart = wasAutoRestart;
                return;
            }
            // Not _backend.StopAsync here: InstallAsync() below already runs the update this cycle
            // exists for, so routing the restart through _backend.StartAsync afterwards would trigger
            // a second, redundant update (UpdateOnStart/AutoUpdate check). BackupOnShutdown/BackupOnStart
            // are applied manually instead — same missing-backup bug class as the Daily Restart/
            // Scheduled tab fix (22.9.2026), just without the backend's update re-check.
            ModAutoUpdate.MarkTried(Server, mods);
            await _manager.StopAsync(Server);
            if (Server.BackupOnShutdown)
            {
                try { await _backup.CreateBackupAsync(Server); }
                catch (Exception ex) { AppendLog($"[WGS] Backup after shutdown failed: {ex.Message}", ConsoleMessageType.Error); }
            }
            // StopPerfMonitoring called by OnStatusChanged

            if (gameUpdate)
            {
                await InstallAsync(); // runs SteamCMD update (and its own backup when backups are enabled)
                if (latest != null)
                {
                    if (!UpdateGuard.Reached(plugin, Server, latest))
                    {
                        AppendLog($"[AutoUpdate] ⚠ The update finished but the installed build is still {plugin.GetSteamInstalledBuildId(Server) ?? "unknown"}, not {latest} — checking the game files once.", ConsoleMessageType.Warning);
                        await RunValidateAsync();
                    }
                    if (UpdateGuard.Reached(plugin, Server, latest)) UpdateGuard.Clear(Server.Id);
                    else
                    {
                        UpdateGuard.MarkFailed(Server.Id, latest);
                        AppendLog($"[AutoUpdate] ⚠ Steam lists build {latest}, but SteamCMD had nothing more to install and the installed build stays {plugin.GetSteamInstalledBuildId(Server) ?? "unknown"}. The server is started as it is and this build is not tried again automatically.", ConsoleMessageType.Warning);
                    }
                }
            }
            else if (Server.BackupEnabled && !Server.BackupOnShutdown && !Server.BackupOnStart)
            {
                try { await _backup.CreateBackupAsync(Server); }
                catch (Exception ex) { AppendLog($"[WGS] Backup before the mod update failed: {ex.Message}", ConsoleMessageType.Error); }
            }

            if (!Server.AutoUpdate)
            {
                Server.AutoRestart = wasAutoRestart;
                return;
            }
            Server.AutoRestart = wasAutoRestart;

            if (Server.AutoUpdateMods)
            {
                try { await ModAutoUpdate.ApplyAsync(Server, line => AppendLog(line, ConsoleMessageType.System)); }
                catch (Exception ex) { AppendLog($"[Mods] ⚠ Mod update failed: {ex.Message}", ConsoleMessageType.Error); }
            }

            if (Server.BackupOnStart)
            {
                try { await _backup.CreateBackupAsync(Server); }
                catch (Exception ex) { AppendLog($"[WGS] Backup before start failed: {ex.Message}", ConsoleMessageType.Error); }
            }
            await _manager.StartAsync(Server);
            // StartPerfMonitoring + StartUpdateTimer called by OnStatusChanged(Running)
            AppendLog("[AutoUpdate] ✅ Updated and restarted.", ConsoleMessageType.System);
            await _notifications.NotifyAsync($"🔄 {Server.DisplayName} updated & restarted", Plugin?.GameName ?? "", "#58A6FF");
        }
        catch (Exception ex)
        {
            Server.AutoRestart = wasAutoRestart;
            AppendLog($"[AutoUpdate] ❌ {ex.Message}", ConsoleMessageType.Error);
        }
    }

    // ── Mod manager ──────────────────────────────────────────────────────────

    private async Task InstallModFrameworkAsync(string framework, string successMessage)
    {
        ModBusy = true;
        try
        {
            var progress = new Progress<(int pct, string msg)>(x =>
                WpfApplication.Current?.Dispatcher?.Invoke(() => ModStatusText = $"[{x.pct}%] {x.msg}"));
            await _backend.InstallModFrameworkAsync(Server, framework, progress);
            AppendLog($"[Mods] ✅ {successMessage}", ConsoleMessageType.System);
        }
        catch (Exception ex)
        {
            AppendLog($"[Mods] ❌ {ex.Message}", ConsoleMessageType.Error);
            WpfApplication.Current?.Dispatcher?.Invoke(() => ModStatusText = $"❌ {ex.Message}");
        }
        finally { ModBusy = false; }
    }

    [RelayCommand]
    private async Task InstallOxideAsync()
    {
        if (Plugin == null || !Plugin.SupportsOxide) return;
        await InstallModFrameworkAsync("oxide", "Oxide installed successfully.");
    }

    [RelayCommand]
    private async Task InstallPaperAsync()
    {
        if (Plugin?.MinecraftFlavor != "paper") return;
        await InstallModFrameworkAsync("paper", "Paper installed successfully.");
    }

    [RelayCommand]
    private async Task InstallSpigotAsync() => await InstallModFrameworkAsync("spigot", "Spigot compiled and installed.");

    [RelayCommand]
    private async Task InstallPurpurAsync() => await InstallModFrameworkAsync("purpur", "Purpur installed successfully.");

    [RelayCommand]
    private async Task InstallFabricAsync() => await InstallModFrameworkAsync("fabric", "Fabric installed successfully.");

    [RelayCommand]
    private async Task InstallForgeAsync() => await InstallModFrameworkAsync("forge", "Forge installed successfully.");

    [RelayCommand]
    private async Task InstallVanillaAsync() => await InstallModFrameworkAsync("vanilla", "Vanilla server installed successfully.");

    [RelayCommand]
    private void OpenPluginFolder()
    {
        if (Plugin == null) return;
        ModManagerService.OpenPluginFolder(Plugin, Server.InstallPath);
    }

    // ── Config editor ───────────────────────────────────────────────────────

    [RelayCommand]
    private async Task LoadConfigFiles()
    {
        ConfigFiles = await _backend.GetConfigFilesAsync(Server);
        if (ConfigFiles.Count > 0) SelectedConfigFile = ConfigFiles[0];
    }

    [RelayCommand]
    private async Task SaveConfigFile()
    {
        if (SelectedConfigFile == null) return;
        try
        {
            await _backend.SaveConfigFileAsync(Server, SelectedConfigFile.Name, ConfigContent);
            AppendLog("[Config] File saved.", ConsoleMessageType.System);
            await RefreshConfigHistory();
        }
        catch (Exception ex) { AppendLog($"[Config] Save failed: {ex.Message}", ConsoleMessageType.Error); }
    }

    [ObservableProperty] private List<Services.ConfigSnapshot> _configHistory = [];

    private async Task RefreshConfigHistory()
    {
        ConfigHistory = SelectedConfigFile == null ? [] : await _backend.GetConfigSnapshotsAsync(Server, SelectedConfigFile.Name);
    }

    [RelayCommand]
    private async Task RestoreConfigSnapshot(Services.ConfigSnapshot? snap)
    {
        if (snap == null || SelectedConfigFile == null) return;
        var result = WpfMsgBox.Show(
            $"Restore the version from {snap.SavedAt:dd.MM.yyyy HH:mm:ss}? The current content will be overwritten " +
            "(but is itself saved to history first, so you can undo this too).",
            "Restore config version", WpfMsgBoxButton.YesNo, WpfMsgBoxImage.Warning);
        if (result != WpfMsgBoxResult.Yes) return;

        try
        {
            await _backend.RestoreConfigSnapshotAsync(Server, snap);
            ConfigContent = await _backend.ReadConfigFileAsync(Server, SelectedConfigFile.Name);
            SelectedConfigFile.Content = ConfigContent;
            AppendLog($"[Config] Restored version from {snap.SavedAt:dd.MM.yyyy HH:mm:ss}.", ConsoleMessageType.System);
            await RefreshConfigHistory();
        }
        catch (Exception ex) { AppendLog($"[Config] Restore failed: {ex.Message}", ConsoleMessageType.Error); }
    }

    partial void OnSelectedConfigFileChanged(Services.ConfigFileEntry? value)
    {
        if (value == null) return;
        _ = LoadSelectedConfigContentAsync(value);
    }

    private async Task LoadSelectedConfigContentAsync(Services.ConfigFileEntry entry)
    {
        try
        {
            ConfigContent = await _backend.ReadConfigFileAsync(Server, entry.Name);
            entry.Content = ConfigContent;
            await RefreshConfigHistory();
        }
        catch (Exception ex) { AppendLog($"[Config] Failed to load {entry.Name}: {ex.Message}", ConsoleMessageType.Error); }
    }

    // ── Players ──────────────────────────────────────────────────────────────

    private bool _playersFetchedOnce;

    private void StartPlayerRefresh()
    {
        _playerRefreshTimer?.Dispose();
        _playerRefreshTimer = new System.Timers.Timer(15_000);
        _playerRefreshTimer.Elapsed  += (_, _) => _ = FetchOnlinePlayersAsync().ContinueWith(t => AppendLog($"[Players] {t.Exception!.InnerException?.Message}", ConsoleMessageType.Warning), System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
        _playerRefreshTimer.AutoReset = true;
        _playerRefreshTimer.Start();
        StartTickRefresh();

        // REST-based player plugins (e.g. Palworld) need a few seconds after the process
        // starts before their HTTP API is actually listening — fetching immediately just
        // logs a noisy "connection refused" warning that the regular 15s poll would avoid.
        if (Plugin is Games.IRestPlayersPlugin)
            _ = Task.Delay(10_000).ContinueWith(_ => FetchOnlinePlayersAsync().ContinueWith(t => AppendLog($"[Players] {t.Exception!.InnerException?.Message}", ConsoleMessageType.Warning), System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted));
        else
            _ = FetchOnlinePlayersAsync().ContinueWith(t => AppendLog($"[Players] {t.Exception!.InnerException?.Message}", ConsoleMessageType.Warning), System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
    }

    private void StopPlayerRefresh()
    {
        _playerRefreshTimer?.Stop();
        _playerRefreshTimer?.Dispose();
        _playerRefreshTimer = null;
        StopTickRefresh();
    }

    // ── Tick rate / server FPS ──────────────────────────────────────────────
    // Read every 30 s while the server runs: from the game's own HTTP API (backend, works in service mode too) or
    // over RCON like the player list. Shown next to Uptime/PID only when the game actually gave a reading.

    private System.Timers.Timer? _tickTimer;
    private string? _tickCommand;                                   // the RCON command that gave a reading
    private readonly HashSet<string> _tickCommandsRefused = [];     // answered, but not with a tick rate

    [ObservableProperty] private string _tickRateText   = "";
    [ObservableProperty] private string _tickRateTip    = "";
    [ObservableProperty] private string _tickRateHealth = "";      // ok / low / bad, "" when the game has no target
    public bool HasTickRate => TickRateText.Length > 0;
    partial void OnTickRateTextChanged(string value) => OnPropertyChanged(nameof(HasTickRate));

    private bool SupportsTickRate => Plugin is Games.ITickRateApiPlugin || Plugin?.HasLogTickRate == true
                                     || (Plugin?.GetTickRateCommands(Server).Count ?? 0) > 0;

    private void StartTickRefresh()
    {
        StopTickRefresh();
        _tickCommand = null;
        _tickCommandsRefused.Clear();
        if (!SupportsTickRate) return;
        _tickTimer = new System.Timers.Timer(30_000) { AutoReset = true };
        _tickTimer.Elapsed += (_, _) => _ = FetchTickRateSafeAsync();
        _tickTimer.Start();
        _ = Task.Delay(20_000).ContinueWith(_ => { if (_tickTimer != null) _ = FetchTickRateSafeAsync(); });
    }

    private void StopTickRefresh()
    {
        _tickTimer?.Stop();
        _tickTimer?.Dispose();
        _tickTimer = null;
        WpfApplication.Current?.Dispatcher?.BeginInvoke(() => { TickRateText = ""; TickRateTip = ""; TickRateHealth = ""; });
    }

    private async Task FetchTickRateSafeAsync()
    {
        try { await FetchTickRateAsync(); }
        catch { /* a missed reading is not worth a console warning; the next tick tries again */ }
    }

    private async Task FetchTickRateAsync()
    {
        if (Plugin == null || !IsRunning) return;
        Games.TickRate? rate = null;
        string source = "";

        // Web API games, and games that write their own stats line (7 Days to Die, Arma Reforger) - through the
        // backend, so it works the same with the background service.
        rate = await _backend.GetTickRateAsync(Server);
        if (rate != null)
            source = Plugin is Games.ITickRateApiPlugin ? "the game's web API" : "the server's log";
        else if (Plugin is not Games.ITickRateApiPlugin && RconConnected && _rcon != null)
        {
            var commands = _tickCommand != null
                ? [_tickCommand]
                : Plugin.GetTickRateCommands(Server).Where(c => !_tickCommandsRefused.Contains(c)).ToList();
            foreach (var cmd in commands)
            {
                string reply;
                await _rconLock.WaitAsync();
                try   { if (_rcon == null) return; reply = await _rcon.SendCommandAsync(cmd); }
                finally { _rconLock.Release(); }
                if (string.IsNullOrWhiteSpace(reply)) return;            // no answer now (starting, busy) - try later
                rate = Plugin.ParseTickRate(cmd, reply);
                if (rate != null) { _tickCommand = cmd; source = $"RCON \"{cmd}\""; break; }
                if (_tickCommand == null) _tickCommandsRefused.Add(cmd);  // e.g. "Unknown command" - try the next one
            }
        }
        // A zero reading means "not measured yet" (Rust reports Framerate 0 for its first minutes) -
        // keep the working command but show nothing rather than a scary 0.
        if (rate is { Value: <= 0 }) rate = null;

        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            if (rate == null || !IsRunning) { TickRateText = ""; TickRateTip = ""; TickRateHealth = ""; return; }
            TickRateText   = rate.Text;
            TickRateHealth = rate.Health;
            var target = rate.Target is > 0 ? $" (target {rate.Target:0.#})" : "";
            TickRateTip = $"How fast the server simulates the game{target}" +
                          (string.IsNullOrEmpty(rate.Detail) ? "" : $" — {rate.Detail}") +
                          $". Read from {source} every 30 seconds.";
        });
    }

    [RelayCommand]
    private async Task RefreshPlayersAsync()
    {
        await FetchOnlinePlayersAsync();
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            PlayerHistory = _playerStats.GetSessions(Server.Id, 50);
            PlayerStatsList = _playerStats.GetPlayerStats(Server.Id, 50);
            RefreshActivityStats();
        });
    }

    private async Task FetchOnlinePlayersAsync()
    {
        if (Plugin == null) return;

        List<Models.OnlinePlayer> parsed;
        // FetchOnlinePlayersAsync runs off a System.Timers.Timer callback (threadpool thread, no
        // UI SynchronizationContext) — RconConnected is an [ObservableProperty] WPF binds to, so
        // it can only be set from the Dispatcher.Invoke block below, not inline in the branches.
        var rconWentStale = false;
        var viaBackend = false;   // backend branches set Server.PlayerCountUnknown themselves

        if (Plugin is Games.IRestPlayersPlugin restPlugin)
        {
            viaBackend = true;
            // Routed through the backend (covers REST/A2S/Minecraft-SLP — see
            // LocalServerBackend.GetOnlinePlayersAsync); GameRegistry.Get returns the same
            // shared plugin instance either way, so LastRestApiError is still readable here.
            parsed = await _backend.GetOnlinePlayersAsync(Server);
            if (restPlugin.LastRestApiError != null)
                AppendLog($"[REST API] {restPlugin.LastRestApiError}", ConsoleMessageType.Warning);
        }
        else if (RconConnected && _rcon != null && Plugin.GetPlayersCommand() != null)
        {
            // RCON is a direct client→game-server socket — stays client-side regardless of
            // "all-in-one" vs. service mode, per IServerBackend's scope (see its doc comment).
            // Prefer RCON when connected — gives UIDs and real names even for games that
            // also support A2S (e.g. Arma Reforger). A2S is the fallback below.
            var cmd = Plugin.GetPlayersCommand()!;
            string response;
            await _rconLock.WaitAsync();
            try   { response = await _rcon.SendCommandAsync(cmd); if (!_rcon.IsConnected) rconWentStale = true; }
            catch { Server.PlayerCountUnknown = true; return; }
            finally { _rconLock.Release(); }

            if (string.IsNullOrWhiteSpace(response)) { Server.PlayerCountUnknown = true; return; }
            parsed = Services.PlayerParserService.Parse(Plugin.EngineFamily, response);
        }
        else if (Plugin is Games.IA2SQueryPlugin or Games.MinecraftPluginBase or Games.BedrockPlugin || Server.GameId == "factorio")
        {
            viaBackend = true;
            // A2S query, Minecraft SLP fallback when RCON isn't connected, or Factorio's
            // console-log-based tracker (no A2S/RCON/REST player source of its own) — all
            // handled by the backend. (When Minecraft RCON IS connected, that's covered by the
            // RCON branch above via GetPlayersCommand(), so this branch is the A2S/no-RCON case.)
            parsed = await _backend.GetOnlinePlayersAsync(Server);
        }
        else
        {
            var cmd = Plugin.GetPlayersCommand();
            if (cmd == null) { Server.PlayerCountUnknown = true; return; }

            string response;
            if (RconConnected && _rcon != null)
            {
                await _rconLock.WaitAsync();
                try   { response = await _rcon.SendCommandAsync(cmd); if (!_rcon.IsConnected) rconWentStale = true; }
                catch { Server.PlayerCountUnknown = true; return; }
                finally { _rconLock.Release(); }
            }
            else { Server.PlayerCountUnknown = true; return; }

            if (string.IsNullOrWhiteSpace(response)) { Server.PlayerCountUnknown = true; return; }
            parsed = Services.PlayerParserService.Parse(Plugin.EngineFamily, response);
        }

        // Keep the model in sync — used by Shut-down-when-empty and the web dashboard's
        // server list (the detail endpoint already gets a live count separately).
        Server.CurrentPlayers = parsed.Count;
        // The RCON branches only get here with a real response; the backend branches set the flag themselves.
        if (!viaBackend) Server.PlayerCountUnknown = false;
        // A failed query returns an empty list — diffing that against the previous list would log everyone as
        // having left (and announce them all joining again once the query recovers). Keep the last known list.
        else if (Server.PlayerCountUnknown) return;

        if (ServiceMode)
        {
            // The service already records sessions and sends the join/leave notifications — here the list is display-only.
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
            {
                OnlinePlayers = parsed;
                PlayerHistory = _playerStats.GetSessions(Server.Id, 50);
                PlayerStatsList = _playerStats.GetPlayerStats(Server.Id, 50);
                RefreshActivityStats();
                if (rconWentStale) RconConnected = false;
            });
            return;
        }

        // Compare against the previous list → session logging
        var prev = OnlinePlayers.ToList();
        var currNames  = parsed.Select(p => p.SteamId.Length > 0 ? p.SteamId : p.Name).ToHashSet();
        var prevNames  = prev.Select(p => p.SteamId.Length > 0 ? p.SteamId : p.Name).ToHashSet();

        var joined = parsed.Where(p => !prevNames.Contains(p.SteamId.Length > 0 ? p.SteamId : p.Name)).ToList();
        var left   = prev.Where(p => !currNames.Contains(p.SteamId.Length > 0 ? p.SteamId : p.Name)).ToList();

        foreach (var p in joined)
            _playerStats.RecordJoin(Server.Id, p.Name, p.SteamId);

        foreach (var p in left)
            _playerStats.RecordLeave(Server.Id, p.Name, p.SteamId);

        // Skip Discord alerts on the very first fetch after opening a server, otherwise
        // every already-connected player would fire a spurious "joined" notification.
        if (_playersFetchedOnce)
        {
            foreach (var p in joined) _ = _notifications.NotifyPlayerEventAsync(Server, p.Name, joined: true, parsed.Count);
            foreach (var p in left)   _ = _notifications.NotifyPlayerEventAsync(Server, p.Name, joined: false, parsed.Count);
        }
        _playersFetchedOnce = true;

        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            OnlinePlayers = parsed;
            PlayerHistory = _playerStats.GetSessions(Server.Id, 50);
            PlayerStatsList = _playerStats.GetPlayerStats(Server.Id, 50);
            RefreshActivityStats();
            if (rconWentStale) RconConnected = false;
        });
    }

    // ── Performance history ──────────────────────────────────────────────────

    private void EnsurePerfModel()
    {
        if (_perfModel != null) return;
        _cpuSeries = new OxyPlot.Series.LineSeries
        {
            Title = "CPU %", Color = OxyPlot.OxyColor.Parse("#58A6FF"),
            StrokeThickness = 2, MarkerType = OxyPlot.MarkerType.None,
        };
        _memSeries = new OxyPlot.Series.LineSeries
        {
            Title = "RAM MB", Color = OxyPlot.OxyColor.Parse("#3FB950"),
            StrokeThickness = 2, MarkerType = OxyPlot.MarkerType.None, YAxisKey = "mem",
        };
        _perfModel = new OxyPlot.PlotModel
        {
            Background          = OxyPlot.OxyColor.FromArgb(0, 0, 0, 0),
            PlotAreaBorderColor = OxyPlot.OxyColor.Parse("#30363d"),
            TextColor           = OxyPlot.OxyColor.Parse("#8b949e"),
        };
        _perfModel.Axes.Add(new OxyPlot.Axes.DateTimeAxis
        {
            Position = OxyPlot.Axes.AxisPosition.Bottom, StringFormat = "HH:mm:ss",
            AxislineColor = OxyPlot.OxyColor.Parse("#30363d"), TicklineColor = OxyPlot.OxyColor.Parse("#30363d"),
            MajorGridlineColor = OxyPlot.OxyColor.Parse("#21262d"), MajorGridlineStyle = OxyPlot.LineStyle.Solid,
        });
        _perfModel.Axes.Add(new OxyPlot.Axes.LinearAxis
        {
            Position = OxyPlot.Axes.AxisPosition.Left, Title = "CPU %", Minimum = 0, Maximum = 100,
            MajorGridlineColor = OxyPlot.OxyColor.Parse("#21262d"), MajorGridlineStyle = OxyPlot.LineStyle.Solid,
        });
        _perfModel.Axes.Add(new OxyPlot.Axes.LinearAxis
        {
            Key = "mem", Position = OxyPlot.Axes.AxisPosition.Right, Title = "RAM MB", Minimum = 0,
            MaximumPadding = 0.15, // headroom so peak usage doesn't look pinned to the top edge
        });
        _perfModel.Series.Add(_cpuSeries);
        _perfModel.Series.Add(_memSeries);
        WpfApplication.Current?.Dispatcher?.Invoke(() => PerfPlot = _perfModel);
    }

    private void UpdatePerfChart()
    {
        var cutoff  = DateTime.Now.AddMinutes(-PerfRangeMinutes);
        var samples = _perfHistory.Get(Server.Id).Where(s => s.Time >= cutoff).ToList();
        EnsurePerfModel();

        // Mutate series + invalidate on the UI thread together â€” this can be called from the
        // 2s timer's background thread, and OxyPlot's renderer reads Points on the UI thread.
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            _cpuSeries!.Points.Clear();
            _memSeries!.Points.Clear();
            foreach (var s in samples)
            {
                var x = OxyPlot.Axes.DateTimeAxis.ToDouble(s.Time);
                _cpuSeries.Points.Add(new OxyPlot.DataPoint(x, s.Cpu));
                _memSeries.Points.Add(new OxyPlot.DataPoint(x, s.MemMb));
            }
            _perfModel!.InvalidatePlot(true);
        });
    }

    private static OxyPlot.PlotModel CreateEmptyPlot()
    {
        var m = new OxyPlot.PlotModel { Background = OxyPlot.OxyColor.FromArgb(0, 0, 0, 0) };
        m.Axes.Add(new OxyPlot.Axes.LinearAxis { Position = OxyPlot.Axes.AxisPosition.Left });
        m.Axes.Add(new OxyPlot.Axes.LinearAxis { Position = OxyPlot.Axes.AxisPosition.Bottom });
        return m;
    }

    // ── Workshop ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task RefreshWorkshopAsync()
    {
        if (Plugin == null || !HasWorkshop) return;
        WorkshopDbMods = await _backend.GetWorkshopModsAsync(Server);
    }

    [RelayCommand]
    private async Task SearchWorkshopAsync()
    {
        if (Plugin == null || !HasWorkshop || string.IsNullOrWhiteSpace(WorkshopSearchQuery)) return;
        WorkshopBusy = true;
        try
        {
            WorkshopSearchResults = await _backend.SearchWorkshopAsync(Server, WorkshopSearchQuery);
        }
        catch (Exception ex) { AppendLog($"[Workshop] Search failed: {ex.Message}", ConsoleMessageType.Error); }
        finally { WorkshopBusy = false; }
    }

    [RelayCommand]
    private async Task InstallWorkshopItemAsync()
    {
        if (!ulong.TryParse(WorkshopItemId, out var id)) { AppendLog("[Workshop] Invalid item ID.", ConsoleMessageType.Warning); return; }
        if (Plugin == null || !HasWorkshop) return;
        await InstallWorkshopByIdAsync(id);
        WorkshopItemId = string.Empty;
    }

    [RelayCommand]
    private async Task InstallWorkshopFromSearchAsync(WorkshopItem? item)
    {
        if (item == null || Plugin == null) return;
        await InstallWorkshopByIdAsync(item.PublishedFileId);
    }

    private async Task InstallWorkshopByIdAsync(ulong id)
    {
        if (Plugin == null || !HasWorkshop) return;
        WorkshopBusy = true;
        try
        {
            var progress = new Progress<(int pct, string msg)>(x =>
                WpfApplication.Current?.Dispatcher?.Invoke(() => AppendLog($"[Workshop] [{x.pct}%] {x.msg}", ConsoleMessageType.System)));
            await _backend.InstallWorkshopItemAsync(Server, id, progress);
            AppendLog($"[Workshop] ✅ Item {id} installed.", ConsoleMessageType.System);
            await RefreshWorkshopAsync();
        }
        catch (Exception ex) { AppendLog($"[Workshop] ❌ {ex.Message}", ConsoleMessageType.Error); }
        finally { WorkshopBusy = false; }
    }

    [RelayCommand]
    private async Task UninstallWorkshopItemAsync(WorkshopMod? mod)
    {
        if (mod == null || Plugin == null) return;
        WorkshopBusy = true;
        try
        {
            await _backend.UninstallWorkshopItemAsync(Server, mod);
            AppendLog($"[Workshop] Removed {mod.ModName}.", ConsoleMessageType.System);
            await RefreshWorkshopAsync();
        }
        catch (Exception ex) { AppendLog($"[Workshop] ❌ {ex.Message}", ConsoleMessageType.Error); }
        finally { WorkshopBusy = false; }
    }

    [RelayCommand]
    private async Task ToggleModEnabled(WorkshopMod? mod)
    {
        if (mod == null) return;
        // WorkshopMod doesn't implement INPC so the CheckBox two-way binding
        // doesn't update mod.IsEnabled before this fires — toggle it manually.
        mod.IsEnabled = !mod.IsEnabled;
        await _backend.SetWorkshopModEnabledAsync(Server, mod, mod.IsEnabled);
    }

    [RelayCommand]
    private async Task UpdateAllModsAsync()
    {
        if (Plugin == null || !HasWorkshop) return;
        WorkshopBusy = true;
        try
        {
            var progress = new Progress<(int pct, string msg)>(x =>
                WpfApplication.Current?.Dispatcher?.Invoke(() => AppendLog($"[Workshop] [{x.pct}%] {x.msg}", ConsoleMessageType.System)));
            await _backend.UpdateModsAsync(Server, onlyThese: null, progress);
            AppendLog("[Workshop] ✅ All mods updated.", ConsoleMessageType.System);
            await RefreshWorkshopAsync();
        }
        catch (Exception ex) { AppendLog($"[Workshop] ❌ {ex.Message}", ConsoleMessageType.Error); }
        finally { WorkshopBusy = false; }
    }

    [RelayCommand]
    private async Task CheckOutdatedModsAsync()
    {
        if (Plugin == null || !HasWorkshop) return;
        WorkshopBusy = true;
        try
        {
            OutdatedMods = await _backend.CheckOutdatedModsAsync(Server);
            if (OutdatedMods.Count == 0)
                AppendLog("[Workshop] All mods are up to date.", ConsoleMessageType.System);
            else
                AppendLog($"[Workshop] {OutdatedMods.Count} outdated mod(s) found.", ConsoleMessageType.Warning);
        }
        catch (Exception ex) { AppendLog($"[Workshop] ❌ {ex.Message}", ConsoleMessageType.Error); }
        finally { WorkshopBusy = false; }
    }

    [RelayCommand]
    private async Task UpdateOutdatedModsAsync()
    {
        if (Plugin == null || !HasWorkshop || OutdatedMods.Count == 0) return;
        WorkshopBusy = true;
        try
        {
            var toUpdate = OutdatedMods.ToList();
            var progress = new Progress<(int pct, string msg)>(x =>
                WpfApplication.Current?.Dispatcher?.Invoke(() => AppendLog($"[Workshop] [{x.pct}%] {x.msg}", ConsoleMessageType.System)));
            for (int i = 0; i < toUpdate.Count; i++)
            {
                var mod = toUpdate[i];
                AppendLog($"[Workshop] Updating {mod.ModName} ({i + 1}/{toUpdate.Count})...", ConsoleMessageType.System);
                await _backend.InstallWorkshopItemAsync(Server, mod.ModId, progress);
            }
            AppendLog($"[Workshop] ✅ {toUpdate.Count} mod(s) updated.", ConsoleMessageType.System);
            OutdatedMods = [];
            await RefreshWorkshopAsync();
        }
        catch (Exception ex) { AppendLog($"[Workshop] ❌ {ex.Message}", ConsoleMessageType.Error); }
        finally { WorkshopBusy = false; }
    }

    // ── Direct Connect ────────────────────────────────────────────────────────

    [RelayCommand]
    private void JoinServer()
    {
        var ip   = string.IsNullOrEmpty(Server.ServerIp) || Server.ServerIp == "0.0.0.0" ? "127.0.0.1" : Server.ServerIp;
        var port = (Plugin?.UseGamePortForConnect == true || Server.QueryPort == 0) ? Server.ServerPort : Server.QueryPort;
        var uri  = $"steam://connect/{ip}:{port}";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex) { AppendLog($"[Connect] {ex.Message}", ConsoleMessageType.Error); }
    }

    [RelayCommand]
    private void CopyConnectionLink()
    {
        var ip   = string.IsNullOrEmpty(Server.ServerIp) || Server.ServerIp == "0.0.0.0" ? "127.0.0.1" : Server.ServerIp;
        var port = (Plugin?.UseGamePortForConnect == true || Server.QueryPort == 0) ? Server.ServerPort : Server.QueryPort;
        var link = $"steam://connect/{ip}:{port}";
        try
        {
            System.Windows.Clipboard.SetText(link);
            AppendLog($"[Connect] Copied: {link}", ConsoleMessageType.System);
        }
        catch (Exception ex) { AppendLog($"[Connect] {ex.Message}", ConsoleMessageType.Error); }
    }

    public bool HasShareableStatusLink => _config.WebApiRequired && _config.WebApiPort > 0;

    [RelayCommand]
    private void CleanupJunkFiles()
    {
        if (IsRunning)
        {
            WpfMsgBox.Show("Stop the server first — junk cleanup only scans/deletes files while it's not running.",
                "Server hygiene", WpfMsgBoxButton.OK, WpfMsgBoxImage.Warning);
            return;
        }

        var junk = _hygiene.ScanJunk(Server);
        if (junk.Count == 0)
        {
            WpfMsgBox.Show("No leftover log files, crash reports or temp files found.",
                "Server hygiene", WpfMsgBoxButton.OK, WpfMsgBoxImage.Information);
            return;
        }

        var totalSize = junk.Sum(j => j.SizeBytes);
        var sizeText  = FormatByteSize(totalSize);
        var byType = junk.GroupBy(j => j.Description).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}(s)");

        var result = WpfMsgBox.Show(
            $"Found {junk.Count} item(s) totaling {sizeText}:\n{string.Join(", ", byType)}\n\n" +
            "This will permanently delete them. Continue?",
            "Server hygiene", WpfMsgBoxButton.YesNo, WpfMsgBoxImage.Warning);
        if (result != WpfMsgBoxResult.Yes) return;

        _hygiene.DeleteJunk(junk);
        AppendLog($"[Hygiene] Deleted {junk.Count} junk item(s) ({sizeText}).", ConsoleMessageType.System);
    }

    [RelayCommand]
    private void CopyStatusLink()
    {
        if (!HasShareableStatusLink)
        {
            AppendLog("[Status] Enable the Web Dashboard in Settings to get a shareable link.", ConsoleMessageType.Warning);
            return;
        }
        var link = $"http://<your-ip>:{_config.WebApiPort}/status/{Server.Id}";
        try
        {
            System.Windows.Clipboard.SetText(link);
            AppendLog($"[Status] Copied: {link} (replace <your-ip> with your machine's address)", ConsoleMessageType.System);
        }
        catch (Exception ex) { AppendLog($"[Status] {ex.Message}", ConsoleMessageType.Error); }
    }

    // ── Player Management ─────────────────────────────────────────────────────

    // Legacy text input (backwards compat)
    [ObservableProperty] private string _playerInput = string.Empty;

    [RelayCommand]
    private async Task KickPlayerAsync()
    {
        if (string.IsNullOrWhiteSpace(PlayerInput) || Plugin == null) return;
        var cmd = Plugin.GetKickCommand(PlayerInput,
            string.IsNullOrWhiteSpace(KickReason) ? "Kicked by admin" : KickReason);
        if (cmd == null) { AppendLog("[Players] Kick not supported.", ConsoleMessageType.Warning); return; }
        await SendRconOrConsole(cmd);
        AppendLog($"[Players] Kicked: {PlayerInput}", ConsoleMessageType.System);
        KickReason = string.Empty;
        _ = FetchOnlinePlayersAsync();
    }

    [RelayCommand]
    private async Task BanPlayerAsync()
    {
        if (string.IsNullOrWhiteSpace(PlayerInput) || Plugin == null) return;
        var reason = string.IsNullOrWhiteSpace(BanReason) ? "Banned by admin" : BanReason;
        var cmd = Plugin.GetBanCommand(PlayerInput, reason);
        if (cmd == null) { AppendLog("[Players] Ban not supported.", ConsoleMessageType.Warning); return; }
        await SendRconOrConsole(cmd);
        AppendLog($"[Players] Banned: {PlayerInput}", ConsoleMessageType.System);
        await SyncBanToGroupAsync(PlayerInput, reason);
        BanReason = string.Empty;
        _ = FetchOnlinePlayersAsync();
    }

    /// <summary>Records a ban in the server's group ban list and replays it on the group's
    /// other currently-running servers of the same game.</summary>
    private async Task SyncBanToGroupAsync(string target, string reason)
    {
        if (string.IsNullOrEmpty(Server.GroupId) || Plugin == null) return;
        _groupBans.AddBan(Server.GroupId, Server.GameId, target, reason);

        IEnumerable<string> siblingIds;
        if (ServiceMode)
        {
            try
            {
                var running = (await _backend.GetServerStatesAsync()).Where(x => x.Status == ServerStatus.Running).Select(x => x.Id).ToHashSet();
                siblingIds = _config.LoadServers()
                    .Where(s => s.Id != Server.Id && s.GameId == Server.GameId && s.GroupId == Server.GroupId && running.Contains(s.Id))
                    .Select(s => s.Id).ToList();
            }
            catch { siblingIds = []; }
        }
        else siblingIds = _manager.GetRunningGroupSiblings(Server).Select(x => x.Id).ToList();

        foreach (var siblingId in siblingIds)
        {
            var cmd = Plugin.GetBanCommand(target, reason);
            if (cmd == null) continue;
            try { await _backend.SendConsoleCommandAsync(siblingId, cmd); }
            catch { }
        }
        AppendLog($"[Group Ban] Synced to {Server.GroupId}.", ConsoleMessageType.System);
    }

    // Kick/Ban suoraan pelaajan kortista
    [RelayCommand]
    private async Task KickOnlinePlayerAsync(Models.OnlinePlayer? player)
    {
        if (player == null || Plugin == null) return;
        var target = player.SteamId.Length > 0 ? player.SteamId : player.Name;
        var reason  = string.IsNullOrWhiteSpace(KickReason) ? "Kicked by admin" : KickReason;
        var cmd     = Plugin.GetKickCommand(target, reason);
        if (cmd == null) { AppendLog("[Players] Kick not supported.", ConsoleMessageType.Warning); return; }
        await SendRconOrConsole(cmd);
        AppendLog($"[Players] Kicked {player.Name} ({reason})", ConsoleMessageType.System);
        KickReason = string.Empty;
        _ = FetchOnlinePlayersAsync();
    }

    [RelayCommand]
    private async Task BanOnlinePlayerAsync(Models.OnlinePlayer? player)
    {
        if (player == null || Plugin == null) return;
        var target = player.SteamId.Length > 0 ? player.SteamId : player.Name;
        var reason  = string.IsNullOrWhiteSpace(BanReason) ? "Banned by admin" : BanReason;
        var cmd     = Plugin.GetBanCommand(target, reason);
        if (cmd == null) { AppendLog("[Players] Ban not supported.", ConsoleMessageType.Warning); return; }
        await SendRconOrConsole(cmd);
        AppendLog($"[Players] Banned {player.Name} ({reason})", ConsoleMessageType.System);
        await SyncBanToGroupAsync(target, reason);
        BanReason = string.Empty;
        _ = FetchOnlinePlayersAsync();
    }

    /// <summary>Re-applies this group's bans (for this game) a few seconds after start, in
    /// case this server missed bans issued while it wasn't running. Ban commands are
    /// idempotent for every supported game, so re-sending an existing ban is harmless.</summary>
    private async Task ReplayGroupBansAsync()
    {
        if (string.IsNullOrEmpty(Server.GroupId) || Plugin == null) return;
        await Task.Delay(10_000);
        if (!IsRunning) return;

        var bans = _groupBans.GetBans(Server.GroupId, Server.GameId);
        foreach (var ban in bans)
        {
            var cmd = Plugin.GetBanCommand(ban.Target, ban.Reason);
            if (cmd == null) continue;
            try { await SendRconOrConsole(cmd); } catch { }
        }
        if (bans.Count > 0)
            AppendLog($"[Group Ban] Re-applied {bans.Count} group ban(s).", ConsoleMessageType.System);
    }

    private async Task SendRconOrConsole(string cmd)
    {
        if (RconConnected && _rcon != null)
        {
            await _rconLock.WaitAsync();
            try
            {
                var r = await _rcon.SendCommandAsync(cmd);
                if (!string.IsNullOrEmpty(r)) AppendLog(r);
                if (!_rcon.IsConnected) RconConnected = false;
            }
            finally { _rconLock.Release(); }
        }
        else
            await _backend.SendConsoleCommandAsync(Server.Id, cmd);
    }

    // ── Templates ─────────────────────────────────────────────────────────────

    [ObservableProperty] private string _templateName        = string.Empty;
    [ObservableProperty] private string _templateCategory    = string.Empty;
    [ObservableProperty] private string _templateTagsInput   = string.Empty;  // pilkkueroteltu
    [ObservableProperty] private string _templateDescription = string.Empty;

    [RelayCommand]
    private async Task SaveAsTemplate()
    {
        if (string.IsNullOrWhiteSpace(TemplateName)) return;
        var tags = TemplateTagsInput
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        await _backend.SaveAsTemplateAsync(Server, TemplateName, TemplateDescription, TemplateCategory, tags);
        var saved = TemplateName;
        TemplateName        = string.Empty;
        TemplateCategory    = string.Empty;
        TemplateTagsInput   = string.Empty;
        TemplateDescription = string.Empty;
        RefreshTemplates();
        AppendLog($"[Template] Saved as template \"{saved}\".", ConsoleMessageType.System);
    }

    [RelayCommand]
    private async Task ApplyTemplate(Models.ServerTemplate? template)
    {
        if (template == null) return;
        await _backend.ApplyTemplateAsync(Server, template);
        AppendLog($"[Template] Applied \"{template.Name}\".", ConsoleMessageType.System);
    }

    [RelayCommand]
    private async Task CloneTemplate(Models.ServerTemplate? template)
    {
        if (template == null) return;
        var clone = await _backend.CloneTemplateAsync(template);
        RefreshTemplates();
        AppendLog($"[Template] Cloned as \"{clone.Name}\".", ConsoleMessageType.System);
    }

    [RelayCommand]
    private async Task DeleteTemplate(Models.ServerTemplate? template)
    {
        if (template == null) return;
        await _backend.DeleteTemplateAsync(template);
        RefreshTemplates();
    }

    [RelayCommand]
    private void ExportTemplate(Models.ServerTemplate? template)
    {
        if (template == null) return;
        var hasImg  = HasCustomImage;
        var ext     = hasImg ? ".wgst" : ".json";
        var filter  = hasImg ? "WGS template with image|*.wgst|JSON file|*.json"
                             : "JSON file|*.json";
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title      = "Export template",
            Filter     = filter,
            FileName   = SanitizeFileName(template.Name) + ext,
            DefaultExt = ext,
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            _templates.ExportSingle(template.Id, dlg.FileName,
                hasImg ? CustomImagePath : null);
            AppendLog($"[Template] Exported: {dlg.FileName}", ConsoleMessageType.System);
        }
        catch (Exception ex)
        {
            AppendLog($"[Template] Export failed: {ex.Message}", ConsoleMessageType.Error);
        }
    }

    [RelayCommand]
    private void ImportTemplates()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title       = "Import templates",
            Filter      = "WGS template|*.wgst;*.json|All files|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        int total = 0;
        foreach (var file in dlg.FileNames)
        {
            try
            {
                var imgDir = Path.Combine(_config.AppDataPath, "server_images");
                var (count, imgPath) = _templates.Import(file, imgDir);
                total += count;
                // If image was extracted and a template was imported, rename image to match new template id
                if (imgPath != null && count > 0)
                {
                    var newId = _templates.All.Last().Id;
                    var dest  = Path.Combine(imgDir, newId + ".png");
                    if (File.Exists(imgPath)) File.Move(imgPath, dest, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Template] Import failed ({Path.GetFileName(file)}): {ex.Message}",
                    ConsoleMessageType.Error);
            }
        }
        if (total > 0)
        {
            RefreshTemplates();
            AppendLog($"[Template] Imported {total} template(s).", ConsoleMessageType.System);
        }
    }

    private void RefreshTemplates()
    {
        OnPropertyChanged(nameof(GameTemplates));
        OnPropertyChanged(nameof(FilteredTemplates));
        OnPropertyChanged(nameof(AvailableCategories));
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    // ── Scheduled tasks ──────────────────────────────────────────────────────

    [RelayCommand]
    private async Task RefreshScheduledTasks()
        => ScheduledTasks = await _backend.GetScheduledTasksAsync(Server.Id);

    [RelayCommand]
    private async Task AddScheduledTask(Services.ScheduledTask? task)
    {
        if (task == null) return;
        task.ServerId   = Server.Id;
        task.ServerName = Server.DisplayName;
        await _backend.AddScheduledTaskAsync(task);
        await RefreshScheduledTasks();
    }

    [RelayCommand]
    private async Task RemoveScheduledTask(Services.ScheduledTask? task)
    {
        if (task == null) return;
        await _backend.RemoveScheduledTaskAsync(task);
        await RefreshScheduledTasks();
    }

    // ── Performance monitoring ───────────────────────────────────────────────

    private void StartPerfMonitoring()
    {
        int pid;
        if (ServiceMode)
        {
            // The process belongs to the background service; it saves its PID to servers.json when the server is running.
            pid = _config.LoadServers().FirstOrDefault(x => x.Id == Server.Id)?.RunningPid ?? 0;
            if (pid <= 0) return;
            _servicePerfPid = pid;
        }
        else
        {
            var inst = _manager.GetInstance(Server.Id);
            if (inst?.Process == null) return;
            pid = inst.Process.Id;
        }
        _perfMonitor.Track(Server.Id, pid);

        lock (_perfLock)
        {
            _perfTimer?.Stop();
            _perfTimer?.Dispose();
            _perfTimer = new System.Timers.Timer(2000);
            _perfTimer.Elapsed += (_, _) =>
            {
                lock (_perfLock)
                {
                    if (_perfTimer == null) return; // stopped between fire and lock
                }
                var m = _perfMonitor.Get(Server.Id);
                if (m == null) return;
                _perfHistory.Record(Server.Id, m.CurrentCpu, m.CurrentMemMb);
                UpdatePerfChart();
                WpfApplication.Current?.Dispatcher?.Invoke(() =>
                {
                    CpuPercent = Math.Round(m.CurrentCpu, 1);
                    MemoryMb   = m.CurrentMemMb;
                    OnPropertyChanged(nameof(UptimeText)); OnPropertyChanged(nameof(PidText));
                });
            };
            _perfTimer.Start();
        }
    }

    /// <summary>
    /// Stops live monitoring for this ViewModel. Does NOT clear recorded history â€” this
    /// runs whenever the ViewModel is disposed (e.g. switching servers, closing WGS), which
    /// must not erase history for a server that's still actually running.
    /// </summary>
    private void StopPerfMonitoring()
    {
        lock (_perfLock)
        {
            _perfTimer?.Stop();
            _perfTimer?.Dispose();
            _perfTimer = null;
        }
        _perfMonitor.Untrack(Server.Id);
        _perfModel  = null;
        _cpuSeries  = null;
        _memSeries  = null;
        WpfApplication.Current?.Dispatcher?.Invoke(() => { CpuPercent = 0; MemoryMb = 0; PerfPlot = CreateEmptyPlot(); });
    }

    // ── Events ───────────────────────────────────────────────────────────────

    private void OnLogReceived(string serverId, ConsoleMessage msg)
    {
        if (serverId != Server.Id) return;
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            Log.Add(msg);
            while (Log.Count > MaxConsoleLines)
                Log.RemoveAt(0);
            if (!string.IsNullOrWhiteSpace(ConsoleFilter))
                OnPropertyChanged(nameof(FilteredLog));
        });
    }

    private void OnStatusChanged(string serverId, ServerStatus status)
    {
        if (serverId != Server.Id) return;
        WpfApplication.Current?.Dispatcher?.Invoke(RefreshStatus);
        _ = _notifications.NotifyServerStatusAsync(Server, status);

        var actionText = status switch
        {
            ServerStatus.Running  => "Server started",
            ServerStatus.Stopped  => "Server stopped",
            ServerStatus.Error    => "Server crashed",
            ServerStatus.Updating => "Server updating",
            ServerStatus.Stopping => "Server stopping",
            _ => null
        };
        if (actionText != null) AddActionLog(actionText);

        // Restart the auto-update timer when the server comes back up (e.g. after crash-restart)
        // StartAsync relay command is NOT called on crash-restarts — ServerManagerService handles that.
        if (status == ServerStatus.Running)
        {
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
            {
                StartPerfMonitoring();
                StartPlayerRefresh();
                if (_updateTimer == null) StartUpdateTimer();
            });
            _ = ReplayGroupBansAsync();
        }
        else if (status == ServerStatus.Stopped || status == ServerStatus.Error)
        {
            WpfApplication.Current?.Dispatcher?.Invoke(() =>
            {
                StopPerfMonitoring();
                _perfHistory.Clear(Server.Id);
                StopPlayerRefresh();
                OnlinePlayers = [];
                Server.CurrentPlayers = 0;
                Server.PlayerCountUnknown = true;
                if (!Server.AutoRestart)
                    StopUpdateTimer();
            });
        }
    }

    private void OnPortsReassigned(Models.GameServer srv)
    {
        if (srv.Id != Server.Id) return;
        WpfApplication.Current?.Dispatcher?.Invoke(() =>
        {
            OnPropertyChanged(nameof(Server));
        });
    }

    private void OnCrashLimitReached(string serverId)
    {
        if (serverId != Server.Id) return;
        WpfApplication.Current?.Dispatcher?.Invoke(StopPerfMonitoring);
        StopUpdateTimer();
        _ = _notifications.NotifyAsync(
            $"⛔ {Server.DisplayName} — Auto-restart disabled",
            $"Server crashed too many times. Manual restart required.",
            "#F85149");
    }

    private void OnSteamOutput(string serverId, string line)
    {
        if (serverId.Length > 0 && serverId != Server.Id) return;
        WpfApplication.Current?.Dispatcher?.Invoke(() => AppendLog(line, ConsoleMessageType.System));
    }

    private void OnSteamProgress(string serverId, int p)
    {
        if (serverId.Length > 0 && serverId != Server.Id) return;
        WpfApplication.Current?.Dispatcher?.Invoke(() => InstallProgress = p);
    }

    private void AppendLog(string text, ConsoleMessageType type = ConsoleMessageType.Info)
    {
        // Split on newlines so batched output (e.g. from BuildTools flush) renders as separate
        // lines, not one invisible block. BeginInvoke (async) so the calling thread never blocks
        // waiting for the UI to process the log — this keeps other servers' buttons responsive.
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        WpfApplication.Current?.Dispatcher?.BeginInvoke(() =>
        {
            foreach (var line in lines)
                Log.Add(new ConsoleMessage { Text = line, Type = type });
        });
    }

    public void AppendConsoleWarning(string text)
        => AppendLog(text, ConsoleMessageType.Warning);

    // The status change itself is written to the history where the server runs (ServerManagerService, which also
    // knows who did it); here an open history only has to be read again once that has been written.
    private void AddActionLog(string action)
    {
        if (_historyWanted) _ = ReloadHistorySoonAsync();
    }

    private async Task ReloadHistorySoonAsync()
    {
        await Task.Delay(1500);
        var d = WpfApplication.Current?.Dispatcher;
        if (d != null) await d.InvokeAsync(LoadHistoryAsync).Task.Unwrap();
    }

    [RelayCommand]
    public async Task LoadHistoryAsync()
    {
        _historyWanted = true;
        if (Interlocked.Exchange(ref _historyLoading, 1) == 1) return;
        try
        {
            var list = await _backend.GetServerEventsAsync(Server.Id);
            History.Clear();
            foreach (var e in list) History.Add(e);
            HistoryStatus = list.Count == 0
                ? "Nothing recorded yet. Starts, stops, crashes, updates, backups and scheduled tasks show up here, with who or what did them."
                : $"{list.Count} events · kept for {ServerEventLog.KeepDays} days · who did it: WGS, a web dashboard user, a Discord user, a schedule or an automatic action";
        }
        catch (Exception ex) { HistoryStatus = "The history could not be read: " + ex.Message; }
        finally { Interlocked.Exchange(ref _historyLoading, 0); }
    }

    // ── Service mode ─────────────────────────────────────────────────────────
    // With a background service the server processes belong to it; this client's own ServerManagerService never
    // sees them, so status and console output are read from the service (MainViewModel polls these).

    private int _serviceLogOffset;
    private bool _servicePollBusy;

    private string? _serviceUptime;
    private bool _serviceStateSeen;
    private int _servicePerfPid;

    /// <summary>Service mode: (re)attaches CPU/RAM monitoring to the service's server process when it is running
    /// and not tracked yet or its PID changed. Called on every state poll.</summary>
    public void EnsureServicePerfMonitoring()
    {
        if (Server.Status != ServerStatus.Running) return;
        var pid = _config.LoadServers().FirstOrDefault(x => x.Id == Server.Id)?.RunningPid ?? 0;
        if (pid <= 0 || (_perfTimer != null && pid == _servicePerfPid)) return;
        StartPerfMonitoring();
    }

    /// <summary>Takes over the status and uptime the service reports. Runs on the UI thread.</summary>
    public void ApplyServiceState(ServerStatus status, string? uptime = null)
    {
        if (_serviceUptime != uptime)
        {
            _serviceUptime = uptime;
            OnPropertyChanged(nameof(UptimeText)); OnPropertyChanged(nameof(PidText));
        }
        var firstSeen = !_serviceStateSeen;
        _serviceStateSeen = true;
        var was = Server.Status;
        if (was == status && !firstSeen) return;
        // A new run starts a fresh console log on the service side: read it from the beginning again.
        if (status is ServerStatus.Starting or ServerStatus.Running && was is not (ServerStatus.Starting or ServerStatus.Running))
            _serviceLogOffset = 0;
        Server.Status = status;
        RefreshStatus();
        if (status == ServerStatus.Running && (was != ServerStatus.Running || firstSeen))
        {
            if (!firstSeen) { AddActionLog("Server started"); _ = ReplayGroupBansAsync(); }
            StartPlayerRefresh();
        }
        else if (status is ServerStatus.Stopped or ServerStatus.Error && (was is not (ServerStatus.Stopped or ServerStatus.Error) || firstSeen))
        {
            if (!firstSeen) AddActionLog(status == ServerStatus.Error ? "Server crashed" : "Server stopped");
            StopPlayerRefresh();
            StopPerfMonitoring();
            _perfHistory.Clear(Server.Id);
            OnlinePlayers = [];
            Server.CurrentPlayers = 0;
            Server.PlayerCountUnknown = true;
        }
    }

    /// <summary>True while the service may still produce console output for this server.</summary>
    public bool NeedsServiceLogPoll => Server.Status is ServerStatus.Starting or ServerStatus.Running or ServerStatus.Stopping
                                       or ServerStatus.Installing or ServerStatus.Updating;

    /// <summary>Fetches new console lines from the service and appends them to the console.</summary>
    public async Task PollServiceLogAsync()
    {
        if (_servicePollBusy) return;
        _servicePollBusy = true;
        try
        {
            var (lines, types, next) = await _backend.GetLogAsync(Server.Id, _serviceLogOffset);
            _serviceLogOffset = next;
            for (var i = 0; i < lines.Count; i++)
                AppendLog(lines[i], Enum.TryParse<ConsoleMessageType>(i < types.Count ? types[i] : "", out var t) ? t : ConsoleMessageType.Info);
        }
        catch { /* service briefly unreachable — try again on the next tick */ }
        finally { _servicePollBusy = false; }
    }

    private void RefreshStatus()
    {
        StatusText = Server.Status switch
        {
            ServerStatus.Running      => Loc.StatusRunning,
            ServerStatus.Starting     => Loc.StatusStarting,
            ServerStatus.Stopping     => Loc.StatusStopping,
            ServerStatus.Installing   => Loc.StatusInstalling,
            ServerStatus.Updating     => Loc.StatusUpdating,
            ServerStatus.Error        => Loc.StatusError,
            ServerStatus.NotInstalled => Loc.StatusNotInstalled,
            _                         => Loc.StatusStopped,
        };
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsStopped));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(StatusColor));
        OnPropertyChanged(nameof(UptimeText)); OnPropertyChanged(nameof(PidText));
    }

    public void Dispose()
    {
        _manager.LogReceived       -= OnLogReceived;
        _manager.StatusChanged     -= OnStatusChanged;
        _manager.CrashLimitReached -= OnCrashLimitReached;
        _manager.PortsReassigned   -= OnPortsReassigned;
        _steamCmd.OutputReceived   -= OnSteamOutput;
        _steamCmd.ProgressChanged  -= OnSteamProgress;
        _network.ServerStatsUpdated -= OnServerStatsUpdated; // prevents memory leaks for removed servers

        StopUpdateTimer();
        StopPerfMonitoring();
        StopPlayerRefresh();
        _workshopIdLookupTimer?.Stop();
        _workshopIdLookupTimer?.Dispose();
        _workshopIdLookupTimer = null;

        if (_rconLock.Wait(TimeSpan.FromSeconds(3)))
        {
            try { _rcon?.Dispose(); _rcon = null; }
            finally { _rconLock.Release(); }
        }
        else
        {
            // Lock timed out during shutdown — dispose anyway to avoid resource leak
            try { _rcon?.Dispose(); } catch { }
            _rcon = null;
        }

        _rconLock.Dispose();
    }

    // ── Plugin-specific settings fields ──────────────────────────────────────
    public List<PluginFieldVm> PluginFields { get; }
}

public partial class PluginFieldVm : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private readonly GameServer _server;
    public WGS.Games.ConfigField Field { get; }

    public PluginFieldVm(GameServer server, WGS.Games.ConfigField field)
    {
        _server = server;
        Field   = field;
    }

    public string Value
    {
        get => _server.GameSpecificSettings.TryGetValue(Field.Key, out var v) ? v : Field.DefaultValue;
        set
        {
            if (value is null) return;   // a combo box reports "nothing selected" while its list is rebuilt
            _server.GameSpecificSettings[Field.Key] = value;
            OnPropertyChanged();
        }
    }

    private bool HasOptions => Field.FieldType == WGS.Games.ConfigFieldType.Dropdown && Field.Options is { Length: > 0 };
    /// <summary>A fixed list: only the listed values are valid.</summary>
    public bool IsChoice => HasOptions && Field.Strict;
    /// <summary>A list of suggestions with a text box: the listed values can be picked, anything else can be typed (custom map, game mode...).</summary>
    public bool IsSuggest => HasOptions && !Field.Strict;
    public bool IsText => !HasOptions;
    /// <summary>Shown under a suggestion list that has no description of its own, so it is clear that a value can be typed.</summary>
    public string SuggestHint => IsSuggest && string.IsNullOrWhiteSpace(Field.Description) ? "Pick a value from the list, or type your own." : string.Empty;
    /// <summary>The field's options, and a value typed earlier that is not one of them so it stays visible.</summary>
    public IReadOnlyList<string> Choices => Field.Options is not { } options ? [] : options.Contains(Value) ? options : [.. options, Value];
}
